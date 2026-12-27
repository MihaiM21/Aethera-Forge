using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Infrastructure.Deployments;
using Aethera.Infrastructure.Jobs;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Aethera.Infrastructure.Handover;

/// <summary>What the switch, the move of data and the way back have in common.</summary>
internal static class HandoverSteps
{
    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Stops containers side by side. A database gets the time to write what it has in memory; an application that ignores the signal must not keep
    /// its visitors waiting that long.
    /// </summary>
    public static Task StopAsync(HandoverRun run, IEnumerable<string> names, CancellationToken ct)
    {
        var timeout = run.App is Service ? TimeSpan.FromSeconds(120) : StopTimeout;
        return Task.WhenAll(names.Select(name =>
            run.RequireAsync<ContainerStopCommand, DockerContainer>(new ContainerStopCommand(name, timeout), $"stop.{name}", "handover.stop_failed", ct)));
    }

    public static bool Works(int status) => status is > 0 and < 500;

    /// <summary>Now only Aethera answers. A site that worked before and fails now is a reason to go back.</summary>
    public static async Task CheckAsync(HandoverRun run, HandoverPlan plan, IReadOnlyDictionary<HandoverSite, int> before, CancellationToken ct)
    {
        foreach (var (site, status) in await run.StatusesAsync(plan, 10, ct))
        {
            var was = before.GetValueOrDefault(site);
            if (Works(was) && !Works(status))
                throw JobFailedException.Permanent("handover.site_fails", "The site does not work from Aethera",
                    $"{site.Scheme}://{site.Host}{site.Path} answered {was} from Coolify's copy and {(status == 0 ? "nothing" : status)} from Aethera.", "check");
            await run.SayAsync($"{site.Scheme}://{site.Host}{site.Path} answers {(status == 0 ? "nothing (as before)" : status)} from Aethera.", ct);
        }
    }

    /// <summary>
    /// The guards go first, so that Coolify's copies count again. Then a check that only those copies pass takes the bridges out of rotation, and only
    /// then do the bridges go, after the requests they still have.
    /// </summary>
    public static async Task RemoveHelpersAsync(HandoverRun run, HandoverPlan plan, CancellationToken ct)
    {
        var mine = (await run.ListAsync(ct)).Where(c => c.Labels.GetValueOrDefault(HandoverPlanner.WorkloadLabel) == run.App.Id.ToString()).ToList();
        List<string> Of(string role) => mine.Where(c => c.Labels.GetValueOrDefault("aethera.role") == role).Select(HandoverPlanner.Name).ToList();
        Task RemoveAsync(string name) => run.RequireAsync<ContainerRemoveCommand, Unit>(new ContainerRemoveCommand(name, Force: true), $"remove.{name}", "handover.cleanup_failed", ct);

        // What Coolify's copies answer decides the check, so it is asked before anything changes.
        var leaving = new List<ContainerSpec>();
        foreach (var pair in plan.Pairs.Where(p => mine.Any(c => HandoverPlanner.Name(c) == p.BridgeName && c.State == ContainerRunState.Running)))
            if (await AnswersAsync(run, pair, ct) is { Count: > 0 } statuses) leaving.Add(HandoverPlanner.LeaveSpec(run.App, pair, statuses, run.Image));
            else await run.SayAsync($"{pair.Former.Name} gives no steady answer to check it by: a request may be lost while the bridge goes.", ct);

        foreach (var name in Of("guard")) await RemoveAsync(name);
        foreach (var spec in leaving) await run.CreateAsync(spec, "leave", ct);
        await Task.Delay(run.Timing.Settle, ct);
        foreach (var name in Of("bridge"))
        {
            await run.TryAsync<ContainerStopCommand, DockerContainer>(new ContainerStopCommand(name, StopTimeout), $"stop.{name}", ct);
            await RemoveAsync(name);
        }

        foreach (var name in Of("leave").Union(leaving.Select(s => s.Name))) await RemoveAsync(name);
    }

    /// <summary>What the Coolify container answers to the request of Caddy's health check, per route; empty unless every route answers the same three times.</summary>
    private static async Task<Dictionary<HandoverRoute, int>> AnswersAsync(HandoverRun run, HandoverPair pair, CancellationToken ct)
    {
        var former = await run.TryAsync<ContainerInspectCommand, DockerContainer>(new ContainerInspectCommand(pair.Former.Name), "former.inspect", ct);
        var address = former.Succeeded ? former.EnsureSucceeded().Networks.FirstOrDefault(n => pair.Networks.Contains(n.Network) && n.IpAddress.Length > 0)?.IpAddress : null;
        var answers = new Dictionary<HandoverRoute, int>();
        if (address is null) return answers;
        foreach (var route in pair.Routes)
        {
            if (route.Site is not { } site) return [];
            var target = new HttpProbeTarget($"http://{address}:{route.Port}{site.InnerPath}", Headers: new Dictionary<string, string> { ["Host"] = site.Host });
            for (var i = 0; i < 3; i++)
            {
                var status = (await run.ProbeAsync(target, ct)).HttpStatus;
                if (!Works(status) || answers.TryGetValue(route, out var earlier) && earlier != status) return [];
                answers[route] = status;
            }
        }

        return answers;
    }

    /// <summary>
    /// Coolify's copy takes over again. Behind the proxy it is started first and gets its visitors back without an interruption, unless the one here
    /// holds a port of the server; a database is stopped here first, because both answer to the same name.
    /// </summary>
    /// <param name="failed">The one here did not work out: it is not started again when Coolify's copy does not come up.</param>
    public static async Task<IReadOnlyList<string>> GiveBackAsync(HandoverRun run, AetheraDbContext db, Workload app, bool failed, CancellationToken ct)
    {
        var containers = await run.ListAsync(ct);
        var plan = HandoverPlanner.Build(app, containers, deployed: true);
        var movedData = app.FormerContainers is { Count: > 0 };
        var names = (app.FormerContainers ?? []).Concat(containers.Where(c => c.Labels.GetValueOrDefault(HandoverPlanner.WorkloadLabel) == app.Id.ToString())
            .SelectMany(c => c.Labels.GetValueOrDefault(HandoverPlanner.FormerLabel, "").Split(',', StringSplitOptions.RemoveEmptyEntries))).Distinct().ToList();

        // Coolify may have replaced its containers meanwhile: whatever it has now is as good, as long as there is something.
        var existing = containers.Select(HandoverPlanner.Name).ToHashSet(StringComparer.Ordinal);
        var start = names.Where(existing.Contains).ToList();
        if (start.Count == 0) start = plan.Former.Where(c => c.Running).Select(c => c.Name).ToList();
        if (start.Count == 0)
            throw JobFailedException.Permanent("handover.former_gone", "Coolify's copy no longer exists", "Its containers were removed. Deploy it in Coolify again, then go back.", "start");

        var own = HandoverPlanner.Own(app, containers).Where(c => c.State is ContainerRunState.Running or ContainerRunState.Restarting).ToList();
        var stopFirst = movedData && (plan.Pairs.Count == 0 || own.Any(c => c.Ports.Any(p => p.HostPort > 0)));
        async Task StopOwnAsync()
        {
            if (own.Count == 0) return;
            await run.SayAsync($"Stopping {string.Join(", ", own.Select(HandoverPlanner.Name))}. Its data stays here.", ct);
            await StopAsync(run, own.Select(HandoverPlanner.Name), ct);
        }

        if (stopFirst) await StopOwnAsync();
        try
        {
            foreach (var name in start)
            {
                await run.SayAsync($"Starting {name}.", ct);
                await run.RequireAsync<ContainerStartCommand, DockerContainer>(new ContainerStartCommand(name), $"start.{name}", "handover.start_failed", ct);
            }

            foreach (var name in start)
            {
                var healthy = await run.ProbeAsync(new ContainerHealthProbeTarget(name), ct, retries: 60, successes: 2);
                if (!healthy.Healthy)
                    throw JobFailedException.Permanent("handover.start_failed", "Coolify's copy does not come up",
                        $"{name}: {healthy.Detail}.{(failed ? "" : " The one in Aethera goes on.")}", "start");
            }

            // Applications here that use it go on finding it under its name.
            foreach (var (network, name) in from c in containers
                                            where start.Contains(HandoverPlanner.Name(c)) && movedData && !HandoverPlanner.Name(c).EndsWith("-proxy", StringComparison.Ordinal)
                                            from n in HandoverPlanner.Own(app, containers).SelectMany(o => o.Networks).Select(n => n.Network).Distinct()
                                            where n.StartsWith("aethera-env-", StringComparison.Ordinal) && c.Networks.All(has => has.Network != n)
                                            select (n, HandoverPlanner.Name(c)))
                await run.TryAsync<NetworkConnectCommand, Unit>(new NetworkConnectCommand(network, name), "place", ct);
        }
        catch (JobFailedException) when (stopFirst && !failed)
        {
            foreach (var name in start) await run.TryAsync<ContainerStopCommand, DockerContainer>(new ContainerStopCommand(name, StopTimeout), $"undo.{name}", CancellationToken.None);
            foreach (var name in own.Select(HandoverPlanner.Name)) await run.TryAsync<ContainerStartCommand, DockerContainer>(new ContainerStartCommand(name), $"undo.{name}", CancellationToken.None);
            throw;
        }

        if (containers.Any(c => c.Labels.GetValueOrDefault(HandoverPlanner.WorkloadLabel) == app.Id.ToString()))
        {
            await Task.Delay(run.Timing.Settle, ct);
            await RemoveHelpersAsync(run, plan, ct);
        }

        if (movedData && !stopFirst) await StopOwnAsync();
        if (movedData)
        {
            // The next switch copies again: Coolify's copy has the newer data from now on.
            var now = DateTimeOffset.UtcNow;
            var live = failed || app.CurrentDeploymentId is not { } id ? null : await db.Deployments.FirstOrDefaultAsync(d => d.Id == id, ct);
            await ConcurrencySupport.SaveWithRetryAsync(db, () =>
            {
                (app.DataMovedAt, app.FormerContainers) = (null, null);
                if (live?.Status == DeploymentStatus.Running) live.MarkStopped(now);
                if (failed) return;
                (app.DesiredState, app.Status, app.StatusChangedAt, app.StatusReason) = (DesiredState.Stopped, WorkloadStatus.Stopped, now, "Coolify's copy took over again");
            }, ct);
        }

        return start;
    }
}
