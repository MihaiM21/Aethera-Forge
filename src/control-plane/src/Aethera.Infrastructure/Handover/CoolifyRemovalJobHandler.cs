using System.Globalization;
using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Infrastructure.Agents.Jobs;
using Aethera.Infrastructure.Backups;
using Aethera.Infrastructure.Crypto;
using Aethera.Infrastructure.Jobs;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aethera.Infrastructure.Handover;

public enum CoolifyRemovalStep
{
    /// <summary>Its containers and networks. Volumes stay.</summary>
    Containers = 0,

    /// <summary>The volumes named in the payload.</summary>
    Volumes = 1,

    /// <summary>The archives of the volumes: the last copy of what was in Coolify.</summary>
    Archives = 2,
}

/// <summary>Payload of <c>server.coolify_remove</c>.</summary>
public sealed class CoolifyRemovalPayload
{
    public Guid ServerId { get; set; }
    public CoolifyRemovalStep Step { get; set; }

    /// <summary>Containers: resources (identifiers in Coolify) that go although something is lost with them. Volumes: the names.</summary>
    public List<string> Names { get; set; } = [];
}

/// <summary>Reads what <see cref="CoolifyRemovalPlanner"/> decides from.</summary>
public static class CoolifyRemovalReader
{
    /// <exception cref="ServerTransportException">The server cannot be reached, or could not list its containers.</exception>
    public static async Task<CoolifyRemovalPlan> ReadAsync(AetheraDbContext db, IServerTransportResolver resolver, Guid serverId, CancellationToken ct)
    {
        var listed = await resolver.ExecuteAsync<ContainerListCommand, IReadOnlyList<DockerContainer>>(
            serverId, new ContainerListCommand(), CommandOptions.For($"coolify-list:{Guid.NewGuid():N}"), ct);
        var workloads = await db.Workloads.AsNoTracking().Include(w => w.Volumes)
            .Where(w => w.ServerId == serverId && w.ImportedFrom == ProxyTakeoverSpec.Coolify && w.ImportedId != null).ToListAsync(ct);
        return CoolifyRemovalPlanner.Build(listed.Outcome.EnsureSucceeded(), workloads);
    }
}

/// <summary>
/// <c>server.coolify_remove</c>: takes Coolify off a server in three steps that are asked for one by one, each harder to undo than the one before
/// (ADR 0022). Every step looks at the server again and can be repeated: what is gone already is skipped.
/// </summary>
public sealed class CoolifyRemovalJobHandler : IJobHandler
{
    public const string JobType = "server.coolify_remove";

    public string Type => JobType;

    public static string LockKey(Guid serverId) => $"server:{serverId}:proxy"; // never while the ports change hands

    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        var sp = context.Services;
        var payload = context.GetPayload<CoolifyRemovalPayload>();
        var db = sp.GetRequiredService<AetheraDbContext>();
        var server = new Remote(context, sp.GetRequiredService<IServerTransportResolver>(), payload.ServerId);
        CoolifyRemovalPlan plan;
        try
        {
            plan = await CoolifyRemovalReader.ReadAsync(db, sp.GetRequiredService<IServerTransportResolver>(), payload.ServerId, cancellationToken);
        }
        catch (ServerTransportException ex)
        {
            throw ServerJobSupport.Translate(ex, "check");
        }

        switch (payload.Step)
        {
            case CoolifyRemovalStep.Containers:
                await RemoveContainersAsync(context, db, server, plan, payload.Names, cancellationToken);
                break;
            case CoolifyRemovalStep.Volumes:
                RequireGone(plan);
                await RemoveVolumesAsync(context, db, server, payload.Names, cancellationToken);
                break;
            default:
                RequireGone(plan);
                await RemoveArchivesAsync(context, db, server, cancellationToken);
                break;
        }
    }

    private static void RequireGone(CoolifyRemovalPlan plan)
    {
        if (plan.Present) throw JobFailedException.Permanent("coolify.still_there", "Coolify's containers are still on the server", "Remove them first.", "check");
    }

    // ---- 1. containers and networks -----------------------------------------------------------------------------------------------------

    private static async Task RemoveContainersAsync(
        JobContext context, AetheraDbContext db, Remote server, CoolifyRemovalPlan plan, List<string> agreed, CancellationToken ct)
    {
        // The state is the one now, not the one the person saw: a database that Coolify started meanwhile is not removed.
        var blocked = plan.Blockers.Concat(plan.Resources.Where(r => r.NeedsConsent && !agreed.Contains(r.Id)).Select(r => $"{r.Name}: {r.Reason}")).ToList();
        if (blocked.Count > 0) throw JobFailedException.Permanent("coolify.blocked", "Coolify cannot be removed yet", string.Join(" ", blocked), "check");

        // Written down first: without the containers nothing says whose a volume was.
        var sizes = await server.SizesAsync(ct);
        var archived = await db.CoolifyLeftovers.AsNoTracking().Where(l => l.ServerId == server.Id && l.Kind == CoolifyLeftoverKind.Archive && l.RemovedAt == null)
            .Select(l => l.Source).ToListAsync(ct);
        foreach (var volume in plan.Volumes)
        {
            var moved = plan.Resources.FirstOrDefault(r => r.Id == volume.ResourceId)?.State == CoolifyResourceState.Moved;
            await CoolifyLeftovers.UpsertAsync(db, new CoolifyLeftover
            {
                ServerId = server.Id, Kind = CoolifyLeftoverKind.Volume, Name = volume.Name, Owner = volume.Owner, Path = volume.Path,
                SizeBytes = sizes.TryGetValue(volume.Name, out var size) ? size : null, Copied = moved && archived.Contains(volume.Name),
            }, ct);
        }

        await context.Log.WriteSystemAsync($"{plan.Volumes.Count} volume(s) stay on the server until you delete them.", ct);
        var before = (await server.ListAsync(ct)).Where(c => c.Labels.ContainsKey("aethera.workload") && c.State == ContainerRunState.Running).Select(HandoverPlanner.Name).ToList();

        // Coolify itself first: it would start its applications again. Its proxy last, its helpers' stand-ins with it.
        var names = plan.Platform.Where(c => HandoverPlanner.Name(c) != HandoverPlanner.ProxyContainer).Select(HandoverPlanner.Name)
            .Concat(plan.Resources.SelectMany(r => r.Containers).Select(HandoverPlanner.Name))
            .Concat(plan.Helpers.Select(HandoverPlanner.Name))
            .Concat(plan.Platform.Where(c => HandoverPlanner.Name(c) == HandoverPlanner.ProxyContainer).Select(HandoverPlanner.Name)).ToList();
        foreach (var name in names)
        {
            await context.Log.WriteSystemAsync($"Removing the container {name}.", ct);
            await server.TryAsync<ContainerStopCommand, DockerContainer>(new ContainerStopCommand(name, TimeSpan.FromSeconds(60)), ct);
            await server.RequireAsync<ContainerRemoveCommand, Unit>(new ContainerRemoveCommand(name, Force: true), "remove", "coolify.remove_failed", ct, missingIsFine: true);
        }

        foreach (var network in plan.Networks)
        {
            foreach (var container in network.Disconnect)
                await server.TryAsync<NetworkDisconnectCommand, Unit>(new NetworkDisconnectCommand(network.Name, container), ct);
            var removed = await server.TryAsync<NetworkRemoveCommand, Unit>(new NetworkRemoveCommand(network.Name), ct);
            await context.Log.WriteSystemAsync(removed.Succeeded || removed.ErrorCode == CommandErrorCode.NotFound
                ? $"Removed the network {network.Name}." : $"The network {network.Name} stays: {removed.ErrorMessage}", ct);
        }

        // There is no copy to go back to any more.
        await db.Workloads.Where(w => w.ServerId == server.Id && w.ImportedFrom == ProxyTakeoverSpec.Coolify && w.FormerContainers != null)
            .ExecuteUpdateAsync(u => u.SetProperty(w => w.FormerContainers, (List<string>?)null), ct);

        var after = (await server.ListAsync(ct)).Where(c => c.State == ContainerRunState.Running).Select(HandoverPlanner.Name).ToHashSet(StringComparer.Ordinal);
        var stopped = before.Where(n => !after.Contains(n)).ToList();
        foreach (var warning in plan.Warnings) await context.Log.WriteSystemAsync(warning, ct);
        await context.Log.WriteSystemAsync(stopped.Count == 0
            ? $"Done: Coolify is gone. All {before.Count} container(s) of Aethera's applications run as before."
            : $"Coolify is gone, but these containers of Aethera do not run any more: {string.Join(", ", stopped)}.", ct);
        context.SetResult(new { removed = names.Count, volumes = plan.Volumes.Count, stopped });
    }

    // ---- 2. volumes ---------------------------------------------------------------------------------------------------------------------

    private static async Task RemoveVolumesAsync(JobContext context, AetheraDbContext db, Remote server, List<string> names, CancellationToken ct)
    {
        // Only what was written down when Coolify went: a name in a request is not enough to delete a volume.
        var volumes = await db.CoolifyLeftovers.Where(l => l.ServerId == server.Id && l.Kind == CoolifyLeftoverKind.Volume && l.RemovedAt == null && names.Contains(l.Name))
            .OrderBy(l => l.Name).ToListAsync(ct);
        var sizes = await server.SizesAsync(ct);
        var containers = await server.ListAsync(ct);
        var used = volumes.Select(v => (v.Name, By: containers.FirstOrDefault(c => c.Mounts.Any(m => m.Type == MountKind.Volume && m.Source == v.Name)))).Where(v => v.By is not null).ToList();
        if (used.Count > 0)
            throw JobFailedException.Permanent("coolify.volume_in_use", "A volume is in use", string.Join(" ", used.Select(v => $"{v.Name} is used by {HandoverPlanner.Name(v.By!)}.")) + " Nothing was deleted.", "check");

        var key = BackupKeys.Current(context.Services.GetRequiredService<MasterKeyring>()).ToSpec();
        foreach (var volume in volumes)
        {
            var exists = sizes.ContainsKey(volume.Name);
            if (exists && !volume.Copied)
            {
                var path = $"coolify/removed/{context.Job.CreatedAt.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}-{volume.Name}.tar.gz.aeb";
                await context.Log.WriteSystemAsync($"Archiving {volume.Name} ({volume.Owner}) as {path}.", ct);
                var saved = await server.RequireAsync<BackupRunCommand, BackupRunOutcome>(
                    new BackupRunCommand(context.JobId.ToString("D"), new VolumeArchiveSource(volume.Name), new LocalBackupLocationSpec(path), key), $"archive.{volume.Name}", "coolify.archive_failed", ct);
                await CoolifyLeftovers.AddArchiveAsync(db, server.Id, path, volume.Name, volume.Owner ?? volume.Name, saved.StoredSizeBytes, ct);
                volume.Copied = true;
                await db.SaveChangesAsync(ct);
            }

            if (exists) await server.RequireAsync<VolumeRemoveCommand, Unit>(new VolumeRemoveCommand(volume.Name), "volume", "coolify.volume_failed", ct, missingIsFine: true);
            volume.RemovedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            await context.Log.WriteSystemAsync($"Deleted the volume {volume.Name} ({volume.Owner}).", ct);
        }

        context.SetResult(new { volumes = volumes.Select(v => v.Name) });
    }

    // ---- 3. archives --------------------------------------------------------------------------------------------------------------------

    private static async Task RemoveArchivesAsync(JobContext context, AetheraDbContext db, Remote server, CancellationToken ct)
    {
        if (await db.CoolifyLeftovers.AnyAsync(l => l.ServerId == server.Id && l.Kind == CoolifyLeftoverKind.Volume && l.RemovedAt == null, ct))
            throw JobFailedException.Permanent("coolify.volumes_first", "Volumes of Coolify are still on the server", "Delete those first: the archives are the last copy.", "check");
        var archives = await db.CoolifyLeftovers.Where(l => l.ServerId == server.Id && l.Kind == CoolifyLeftoverKind.Archive && l.RemovedAt == null).ToListAsync(ct);
        if (archives.Count > 0)
            await server.RequireAsync<BackupDeleteCommand, Unit>(
                new BackupDeleteCommand([.. archives.Select(a => (BackupLocationSpec)new LocalBackupLocationSpec(a.Name))]), "archives", "coolify.archives_failed", ct);
        foreach (var archive in archives) archive.RemovedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await context.Log.WriteSystemAsync($"Deleted {archives.Count} archive(s). Nothing of Coolify's data is left that Aethera knows of.", ct);
        context.SetResult(new { archives = archives.Count });
    }

    /// <summary>The commands of this job to its server.</summary>
    private sealed class Remote(JobContext context, IServerTransportResolver resolver, Guid serverId)
    {
        private int _step;

        public Guid Id => serverId;

        public async Task<CommandOutcome<TResult>> TryAsync<TCommand, TResult>(TCommand command, CancellationToken ct) where TCommand : IServerCommand<TResult>
        {
            try
            {
                return (await resolver.ExecuteAsync<TCommand, TResult>(serverId, command,
                    ServerJobSupport.Options(context, $"coolify.{context.Attempt}.{Interlocked.Increment(ref _step)}"), ct)).Outcome;
            }
            catch (ServerTransportException ex)
            {
                throw ServerJobSupport.Translate(ex, "server");
            }
        }

        public async Task<TResult> RequireAsync<TCommand, TResult>(TCommand command, string step, string code, CancellationToken ct, bool missingIsFine = false)
            where TCommand : IServerCommand<TResult>
        {
            var outcome = await TryAsync<TCommand, TResult>(command, ct);
            if (outcome.Succeeded) return outcome.EnsureSucceeded();
            return missingIsFine && outcome.ErrorCode == CommandErrorCode.NotFound ? default! : throw ServerJobSupport.Translate(outcome, step, code);
        }

        public Task<IReadOnlyList<DockerContainer>> ListAsync(CancellationToken ct) =>
            RequireAsync<ContainerListCommand, IReadOnlyList<DockerContainer>>(new ContainerListCommand(), "list", "coolify.list_failed", ct);

        /// <summary>Every volume of the server; the size is 0 when it is not known.</summary>
        public async Task<Dictionary<string, long>> SizesAsync(CancellationToken ct) =>
            (await RequireAsync<VolumeListCommand, IReadOnlyList<DockerVolume>>(new VolumeListCommand(IncludeSizes: true), "volumes", "coolify.list_failed", ct))
            .DistinctBy(v => v.Name).ToDictionary(v => v.Name, v => Math.Max(0, v.SizeBytes), StringComparer.Ordinal);
    }
}
