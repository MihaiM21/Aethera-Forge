using System.Globalization;
using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Engine.Deployments;
using Aethera.Infrastructure.Backups;
using Aethera.Infrastructure.Crypto;
using Aethera.Infrastructure.Deployments;
using Aethera.Infrastructure.Jobs;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aethera.Infrastructure.Handover;

/// <summary>Part of the payload of <c>application.deploy</c>: this deployment takes over from the copy in Coolify, with its data (ADR 0020).</summary>
public sealed class DataTakeoverRequest
{
    /// <summary>Open the ports of the server that Coolify opens for it.</summary>
    public bool PublishPorts { get; set; } = true;

    /// <summary>Go ahead although Coolify's copy keeps data that cannot be copied (folders of the server).</summary>
    public bool LeaveData { get; set; }
}

/// <summary>
/// Moves a workload together with its data. It is a deployment, because the container here must not run before its volume is filled, and has to be
/// created with the host ports that Coolify's copy holds until it stops. When the image is ready:
/// <list type="number">
/// <item>everything that can fail without harm is done while Coolify's copy still works: the volumes here, their archive, the free space;</item>
/// <item>visitors are sent to the bridge, which lets them wait;</item>
/// <item>Coolify's copy is stopped (<see cref="Workload.FormerContainers"/>), each volume is archived, encrypted, and the archive unpacked here;</item>
/// <item><see cref="Workload.DataMovedAt"/> is set, and the deployment goes on.</item>
/// </list>
/// Coolify's volumes are only ever read. When the deployment does not get to run, its copy is started again (<see cref="FollowUpAsync"/>).
/// </summary>
internal sealed class DataTakeover
{
    private static readonly char[] Newlines = ['\r', '\n'];

    private readonly HandoverRun _run;
    private readonly AetheraDbContext _db;
    private readonly Deployment _deployment;
    private readonly HandoverPlan _plan;
    private readonly DataTakeoverRequest _request;
    private readonly DataTakeoverSteps _steps;
    private IReadOnlyDictionary<HandoverSite, int>? _before;
    private Func<string, string?> _env = _ => null;

    private DataTakeover(HandoverRun run, AetheraDbContext db, Deployment deployment, HandoverPlan plan, DataTakeoverRequest request)
    {
        (_run, _db, _deployment, _plan, _request) = (run, db, deployment, plan, request);
        _steps = new DataTakeoverSteps(ct => Guarded(DeploymentStep.Container, CopyAsync, ct), ct => Guarded(DeploymentStep.HealthCheck, CheckAsync, ct));
    }

    private Workload App => _run.App;

    /// <summary>Null when this deployment takes nothing over.</summary>
    public static async Task<DataTakeover?> BeginAsync(JobContext context, AetheraDbContext db, Workload app, Deployment deployment, CancellationToken ct)
    {
        if (context.GetPayload<DeployPayload>().TakeOver is not { } request) return null;
        var run = HandoverRun.For(context, app);
        var plan = await run.PlanAsync(ct);
        // A later attempt goes on where the first one stopped: that one was checked.
        if (app.FormerContainers is not { Count: > 0 })
        {
            var blocked = plan.Blockers.Concat(plan.DataBlocker is { } data && !request.LeaveData ? [data] : []).ToList();
            if (plan.State == HandoverState.Aethera) blocked.Add("It already runs here with its data.");
            if (blocked.Count > 0) throw JobFailedException.Permanent("handover.blocked", "It cannot be moved yet", string.Join(" ", blocked), "check");
        }

        return new(run, db, deployment, plan, request);
    }

    /// <summary>The configuration this deployment runs with: Coolify's host ports, free as soon as its copy stops.</summary>
    public async Task<DeploymentSnapshot> AmendAsync(DeploymentSnapshot snapshot, CancellationToken ct)
    {
        if (!_request.PublishPorts || _plan.Ports.Count == 0) return snapshot;
        if (snapshot.Compose is { } compose)
        {
            if (_plan.Ports.Where(p => p.ContainerPort == 0).Select(p => p.HostPort).ToList() is { Count: > 0 } separate)
                await _run.SayAsync($"Port {string.Join(", ", separate)} is opened by Coolify outside the compose file. Add it under ports: of the service to keep it.", ct);
            return snapshot with { Compose = compose with { PublishPorts = compose.PublishPorts || _plan.Ports.Any(p => p.ContainerPort > 0) } };
        }

        var ports = snapshot.Ports.ToList();
        foreach (var former in _plan.Ports)
        {
            var at = former.ContainerPort == 0 ? ports.Count > 0 ? 0 : -1 : ports.FindIndex(p => p.ContainerPort == former.ContainerPort && p.Protocol == PortProtocol.Tcp);
            if (at < 0 || ports[at].PublishedPort is not null)
            {
                if (at < 0 || ports[at].PublishedPort != former.HostPort)
                    await _run.SayAsync($"Port {former.HostPort} of the server is not opened again: {(at < 0 ? "this application does not list the port behind it" : $"{ports[at].ContainerPort} is already published on {ports[at].PublishedPort}")}.", ct);
                continue;
            }

            ports[at] = ports[at] with { PublishedPort = former.HostPort, BindScope = former.Loopback ? PortBindScope.Loopback : PortBindScope.Public };
        }

        return snapshot with { Ports = ports };
    }

    /// <param name="env">The variables the workload runs with, for engines that have to be asked something.</param>
    public DataTakeoverSteps Steps(Func<string, string?> env)
    {
        _env = env;
        return _steps;
    }

    // ---- the copy -----------------------------------------------------------------------------------------------------------------------

    private async Task CopyAsync(CancellationToken ct)
    {
        if (App.DataMovedAt is not null)
        {
            _steps.Copying = true;
            await _run.SayAsync("The data is already here: an earlier attempt copied it.", ct);
            return;
        }

        // Again, because compose only names its volumes once its containers exist.
        var plan = await _run.PlanAsync(ct);
        await HandoverSteps.StopAsync(_run, HandoverPlanner.Own(App, await _run.ListAsync(ct)).Where(c => c.State == ContainerRunState.Running).Select(HandoverPlanner.Name), ct);

        // Nothing below touches Coolify's copy until the line that says so.
        await PrepareVolumesAsync(plan, ct);
        if (App is Service { TemplateKey: "redis" }) await RequireAppendOnlyAsync(plan, ct);
        _before = await _run.StatusesAsync(plan, 1, ct);

        var former = App.FormerContainers is { Count: > 0 } resumed ? resumed
            : [.. plan.Former.Where(c => c.Running).Select(c => c.Name), .. plan.PortProxy is { } proxy ? (IEnumerable<string>)[proxy] : []];
        _steps.Copying = true;
        // Written down first: whatever happens from here on, it is known what has to run again.
        await ConcurrencySupport.SaveWithRetryAsync(_db, () => App.FormerContainers = former.Count > 0 ? former : [.. plan.Former.Select(c => c.Name)], ct);

        if (plan.Pairs.Count > 0)
        {
            await _run.SayAsync("Visitors wait from here on, until the application runs with its data.", ct);
            foreach (var pair in plan.Pairs) await _run.CreateAsync(HandoverPlanner.BridgeSpec(App, pair, former, _run.Image, hold: true), "bridge", ct);
            foreach (var pair in plan.Pairs) await _run.CreateAsync(HandoverPlanner.GuardSpec(App, pair, _run.Image), "guard", ct);
            await Task.Delay(_run.Timing.Settle, ct);
        }

        var stopped = DateTimeOffset.UtcNow;
        // What writes to a database stops before the database does.
        var holdsData = plan.Volumes.Select(v => v.Container).ToHashSet(StringComparer.Ordinal);
        await _run.SayAsync($"Stopping {string.Join(", ", former)}. Coolify's copy is kept, with its data, for the way back.", ct);
        foreach (var group in former.GroupBy(holdsData.Contains).OrderBy(g => g.Key))
            await HandoverSteps.StopAsync(_run, group, ct);

        foreach (var volume in plan.Volumes)
        {
            var archive = Archive(volume.Source);
            await _run.SayAsync($"Archiving {volume.Source} ({volume.Path}).", ct);
            var saved = await ArchiveAsync(volume.Source, archive, ct);
            await RememberAsync(archive, volume.Source, saved, ct);
            await _run.SayAsync($"Unpacking it into {volume.Target}.", ct);
            var restored = await _run.RequireLongAsync<BackupRestoreCommand, BackupRestoreOutcome>(
                new BackupRestoreCommand(saved.BackupId, new LocalBackupLocationSpec(archive), Key(), new VolumeRestoreSink(volume.Target, ClearFirst: true), saved.StoredSha256),
                $"restore.{volume.Target}", "handover.copy_failed", ct);
            if (restored.RestoredBytes != saved.RawSizeBytes)
                throw JobFailedException.Permanent("handover.copy_failed", "The data did not arrive complete",
                    $"{volume.Source}: {saved.RawSizeBytes} bytes were archived and {restored.RestoredBytes} unpacked.", "copy");
            await _run.SayAsync($"{volume.Path}: {Size(saved.RawSizeBytes)} compressed, checked. The archive stays on the server as {archive} (encrypted with key {Key().KeyId}).", ct);
        }

        await ConcurrencySupport.SaveWithRetryAsync(_db, () => App.DataMovedAt = DateTimeOffset.UtcNow, ct);
        await _run.SayAsync($"The data is here after {(DateTimeOffset.UtcNow - stopped).TotalSeconds:0} s. Starting on it.", ct);
    }

    /// <summary>
    /// Creates what is missing and archives what is there: it may be data from an earlier move, and archiving also proves, while nothing has stopped
    /// yet, that this server can do it (the helper image is there, the agent is new enough).
    /// </summary>
    private async Task PrepareVolumesAsync(HandoverPlan plan, CancellationToken ct)
    {
        var volumes = (await _run.RequireAsync<VolumeListCommand, IReadOnlyList<DockerVolume>>(new VolumeListCommand(IncludeSizes: true), "volumes", "handover.list_failed", ct))
            .ToDictionary(v => v.Name, StringComparer.Ordinal);
        long SizeOf(string name) => volumes.TryGetValue(name, out var v) && v.SizeBytes > 0 ? v.SizeBytes : 0;

        // The archive is compressed and mostly smaller than the data: counting it in full leaves room for what else is written meanwhile.
        var needed = plan.Volumes.Sum(v => 2 * SizeOf(v.Source) + SizeOf(v.Target));
        var since = DateTimeOffset.UtcNow.AddMinutes(-15);
        var disk = await _db.MetricSamples.AsNoTracking()
            .Where(m => m.ServerId == App.ServerId && m.ContainerId == null && m.Timestamp >= since && m.DiskTotalBytes != null && m.DiskUsedBytes != null)
            .OrderByDescending(m => m.Timestamp).Select(m => m.DiskTotalBytes - m.DiskUsedBytes).FirstOrDefaultAsync(ct);
        if (disk is { } free && free < needed + (1L << 30))
            throw JobFailedException.Permanent("handover.disk_full", "There is not enough free space for a copy and its archive",
                $"{Size(needed + (1L << 30))} are needed and {Size(free)} are free. Coolify's copy was not touched.", "check");
        await _run.SayAsync($"To copy: {string.Join(", ", plan.Volumes.Select(v => $"{v.Path} ({(SizeOf(v.Source) > 0 ? Size(SizeOf(v.Source)) : "size unknown")})").DefaultIfEmpty("nothing, it keeps no data"))}.", ct);

        foreach (var target in plan.Volumes.Select(v => v.Target).Distinct(StringComparer.Ordinal))
        {
            var archive = Archive("before-" + target);
            var isNew = !volumes.ContainsKey(target);
            if (isNew)
                await _run.RequireAsync<VolumeCreateCommand, DockerVolume>(
                    new VolumeCreateCommand(target, Labels: new Dictionary<string, string> { ["aethera.managed"] = "true", ["aethera.workload"] = App.Id.ToString() }),
                    $"volume.{target}", "handover.volume_failed", ct);
            var saved = await ArchiveAsync(target, archive, ct);
            if (isNew)
            {
                await _run.TryAsync<BackupDeleteCommand, Unit>(new BackupDeleteCommand([new LocalBackupLocationSpec(archive)]), "archive.delete", ct);
                continue;
            }

            await RememberAsync(archive, target, saved, ct);
            await _run.SayAsync($"What {target} held is archived as {archive}, before it is replaced.", ct);
        }
    }

    /// <summary>
    /// The Redis template starts with an append-only file, and Redis then ignores a snapshot next to it: a data folder without that file would come up
    /// empty. Coolify's own default has it.
    /// </summary>
    private async Task RequireAppendOnlyAsync(HandoverPlan plan, CancellationToken ct)
    {
        if (plan.Former.FirstOrDefault(c => c.Running) is not { } redis)
            throw JobFailedException.Permanent("handover.redis_stopped", "Start Redis in Coolify first", "Whether its data folder can be used here is only known while it runs.", "check");
        var password = _env("REDIS_PASSWORD");
        var asked = await _run.RequireAsync<ContainerExecCommand, ContainerExecOutcome>(new ContainerExecCommand(redis.Name,
            ["sh", "-c", "if env -u REDISCLI_AUTH redis-cli ping 2>/dev/null | grep -q PONG; then unset REDISCLI_AUTH; fi; redis-cli CONFIG GET appendonly"],
            string.IsNullOrEmpty(password) ? null : [EnvVarSpec.OfSecret("REDISCLI_AUTH", password)], OutputTailBytes: 1024), "redis", "handover.redis_unknown", ct);
        var answer = asked.OutputTail.Split(Newlines, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        if (answer == "yes") return;
        throw answer == "no"
            ? JobFailedException.Permanent("handover.redis_snapshots", "This Redis keeps its data in snapshots only",
                "Here Redis reads an append-only file. Turn it on in Coolify's copy (redis-cli CONFIG SET appendonly yes), wait a moment, then move it. Nothing was touched.", "check")
            : JobFailedException.Permanent("handover.redis_unknown", "Coolify's Redis did not answer",
                "It was asked how it keeps its data, with the password this service has. Check REDIS_PASSWORD. Nothing was touched.", "check");
    }

    private string Archive(string volume) =>
        $"coolify/{App.Slug}-{App.Id.ToString("N")[^8..]}/{_deployment.CreatedAt.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}-{volume}.tar.gz.aeb";

    private Task<BackupRunOutcome> ArchiveAsync(string volume, string path, CancellationToken ct) =>
        _run.RequireLongAsync<BackupRunCommand, BackupRunOutcome>(
            new BackupRunCommand(_deployment.Id.ToString("D"), new VolumeArchiveSource(volume), new LocalBackupLocationSpec(path), Key()), $"archive.{path}", "handover.archive_failed", ct);

    /// <summary>So that the archives can be listed and deleted when Coolify goes (ADR 0022).</summary>
    private Task RememberAsync(string path, string volume, BackupRunOutcome saved, CancellationToken ct) =>
        CoolifyLeftovers.AddArchiveAsync(_db, App.ServerId, path, volume, App.Name, saved.StoredSizeBytes, ct);

    private BackupEncryptionSpec Key() => BackupKeys.Current(_run.Context.Services.GetRequiredService<MasterKeyring>()).ToSpec();

    // ---- after the start ----------------------------------------------------------------------------------------------------------------

    private async Task CheckAsync(CancellationToken ct)
    {
        var plan = await _run.PlanAsync(ct);
        if (plan.Pairs.Count == 0 || _before is null) return;
        await HandoverSteps.CheckAsync(_run, plan, _before, ct);
    }

    /// <summary>The deployment runs: the ports it opened become part of the configuration, so the next one opens them too.</summary>
    public async Task FinishAsync(DeploymentSnapshot snapshot, CancellationToken ct)
    {
        var opened = snapshot.Ports.Where(p => p.PublishedPort is not null).ToList();
        await ConcurrencySupport.SaveWithRetryAsync(_db, () =>
        {
            foreach (var port in App.Ports)
                if (port.PublishedPort is null && opened.FirstOrDefault(p => p.ContainerPort == port.ContainerPort && p.Protocol == port.Protocol) is { } now)
                    (port.PublishedPort, port.BindScope) = (now.PublishedPort, now.BindScope);
            if (App is Application { ComposeSource: { } compose } && snapshot.Compose is { PublishPorts: true }) compose.PublishPorts = true;
        }, ct);
        if (opened.Count > 0) await _run.SayAsync($"Port {string.Join(", ", opened.Select(p => p.PublishedPort))} of the server leads here now.", ct);
        await _run.SayAsync("Done: it runs in Aethera with its data. Coolify's copy is stopped and kept. Do not start it again there: two copies would then work on different data.", ct);
    }

    /// <summary>Runs after the deploy job ended: a deployment that did not get to run gives everything back to Coolify's copy. Never throws.</summary>
    public static async Task FollowUpAsync(JobContext context, DeployPayload payload)
    {
        if (payload.TakeOver is null) return;
        try
        {
            await using var scope = context.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
            var deployment = await db.Deployments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == payload.DeploymentId, CancellationToken.None);
            // Still in progress: another attempt is coming and goes on.
            if (deployment?.Status is not (DeploymentStatus.Failed or DeploymentStatus.Cancelled)) return;
            var app = await DeployJobHandler.LoadWorkloadAsync(db, deployment.WorkloadId, CancellationToken.None);
            if (app is not { FormerContainers.Count: > 0 }) return;
            await context.Log.WriteSystemAsync("The move did not work out. Going back to Coolify's copy, whose data was never changed.", CancellationToken.None);
            await HandoverSteps.GiveBackAsync(HandoverRun.For(context, app), db, app, failed: true, CancellationToken.None);
            await context.Log.WriteSystemAsync("Coolify's copy works again, on its own data.", CancellationToken.None);
        }
        catch (Exception ex)
        {
            try
            {
                var why = ex is JobFailedException or ServerTransportException ? context.Secrets.Redact(ex.Message) : ex.GetType().Name;
                await context.Log.WriteSystemAsync($"Coolify's copy could not be started again ({why}). Use Back to Coolify, or start it in Coolify.", CancellationToken.None);
            }
            catch (Exception)
            {
                // Narration only.
            }
        }
    }

    private static async Task Guarded(DeploymentStep step, Func<CancellationToken, Task> action, CancellationToken ct)
    {
        try
        {
            await action(ct);
        }
        catch (JobFailedException ex)
        {
            throw new DeploymentFailure(step, ex.Error.Retryable ? FailureCodes.ServerUnavailable : ex.Error.Code,
                ex.Error.Detail is { Length: > 0 } detail ? $"{ex.Error.Title}: {detail}" : ex.Error.Title, ex);
        }
    }

    private static string Size(long bytes) => bytes < 1L << 20 ? $"{Math.Max(1, bytes >> 10)} KiB" : bytes < 1L << 30 ? $"{bytes / 1048576.0:0.#} MiB" : $"{bytes / 1073741824.0:0.##} GiB";
}
