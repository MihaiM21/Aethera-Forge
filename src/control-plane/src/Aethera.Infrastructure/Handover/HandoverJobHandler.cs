using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Infrastructure.Jobs;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aethera.Infrastructure.Handover;

public enum HandoverAction
{
    /// <summary>Visitors go to Aethera; the Coolify copy is stopped and kept.</summary>
    Switch = 0,

    /// <summary>The Coolify copy is started again and gets its visitors back.</summary>
    Revert = 1,
}

/// <summary>Payload of <c>application.handover</c>.</summary>
public sealed class HandoverPayload
{
    public Guid ApplicationId { get; set; }
    public HandoverAction Action { get; set; }

    /// <summary>Switch although Coolify's copy has data that is not here.</summary>
    public bool LeaveData { get; set; }
}

/// <summary>
/// <c>application.handover</c> (lock key <c>app:&lt;id&gt;</c>, like a deployment): moves the visitors of an imported application between its Coolify
/// copy and Aethera without an interruption (ADR 0019). Every step looks at the server first and can be repeated; a switch that does not work takes
/// back what it did, with the Coolify copy never touched before the visitors are seen to arrive here.
/// </summary>
public sealed class HandoverJobHandler : IJobHandler
{
    public const string JobType = "application.handover";

    public string Type => JobType;

    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        var sp = context.Services;
        var db = sp.GetRequiredService<AetheraDbContext>();
        var payload = context.GetPayload<HandoverPayload>();
        var app = await db.Workloads.Include(w => w.Volumes).FirstOrDefaultAsync(w => w.Id == payload.ApplicationId, cancellationToken)
                  ?? throw JobFailedException.Permanent("application.not_found", "The application no longer exists", failedStep: "start");
        var run = HandoverRun.For(context, app);
        if (payload.Action == HandoverAction.Switch) await SwitchAsync(run, payload.LeaveData, cancellationToken);
        else await RevertAsync(run, db, cancellationToken);
    }

    // ---- to Aethera ---------------------------------------------------------------------------------------------------------------------

    private static async Task SwitchAsync(HandoverRun run, bool leaveData, CancellationToken ct)
    {
        var plan = await run.PlanAsync(ct);
        if (plan.State == HandoverState.Aethera) { await run.SayAsync("The visitors already go to Aethera.", ct); return; }
        var data = plan.DataBlocker ?? (plan.Volumes.Count > 0 ? "Coolify's copy keeps data in volumes." : null);
        var blocked = plan.Blockers.Concat(data is not null && !leaveData ? [data] : []).ToList();
        if (blocked.Count > 0) throw JobFailedException.Permanent("handover.blocked", "The application cannot be switched yet", string.Join(" ", blocked), "check");

        var before = await run.StatusesAsync(plan, 1, ct);
        await CheckSuccessorsAsync(run, plan, before, ct);
        var former = plan.Former.Where(c => c.Running).Select(c => c.Name).ToList();
        try
        {
            foreach (var pair in plan.Pairs)
            {
                await run.SayAsync($"Starting the bridge for {pair.Former.Name}: port {string.Join(", ", pair.Ports)} to {pair.Target}.", ct);
                await run.CreateAsync(HandoverPlanner.BridgeSpec(run.App, pair, former, run.Image), "bridge", ct);
                await WaitForVisitorsAsync(run, plan, pair, ct);
            }

            await run.SayAsync("Visitors reach Aethera. Taking Coolify's copy out of rotation while it still runs.", ct);
            foreach (var pair in plan.Pairs) await run.CreateAsync(HandoverPlanner.GuardSpec(run.App, pair, run.Image), "guard", ct);
            await Task.Delay(run.Timing.Settle, ct);
            await HandoverSteps.CheckAsync(run, plan, before, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ct.IsCancellationRequested)
        {
            // Coolify's copy has not been touched: taking the helpers away puts everything back. Not cancellable, or half of it would stay.
            await run.SayAsync("The switch did not work out. Going back to Coolify's copy, which never stopped.", CancellationToken.None);
            await HandoverSteps.RemoveHelpersAsync(run, plan, CancellationToken.None);
            throw;
        }

        foreach (var name in former)
        {
            await run.SayAsync($"Stopping {name}. It is kept for the way back.", ct);
            await run.RequireAsync<ContainerStopCommand, DockerContainer>(new ContainerStopCommand(name, HandoverSteps.StopTimeout), $"stop.{name}", "handover.stop_failed", ct);
        }

        await run.SayAsync("Done: the application is served by Aethera. Switch off its automatic deployments in Coolify, so that a push does not start the old copy again.", ct);
        run.Context.SetResult(new { state = "aethera", stopped = former });
    }

    /// <summary>Asks the application here directly, before any visitor can reach it: one that hangs or fails would lose them their requests.</summary>
    private static async Task CheckSuccessorsAsync(HandoverRun run, HandoverPlan plan, IReadOnlyDictionary<HandoverSite, int> before, CancellationToken ct)
    {
        var containers = await run.ListAsync(ct);
        var network = Engine.Deployments.DeploymentPlanBuilder.EnvironmentNetwork(run.App.EnvironmentId);
        foreach (var pair in plan.Pairs)
        {
            var address = HandoverPlanner.Successor(run.App, pair, containers)?.Networks.FirstOrDefault(n => n.Network == network)?.IpAddress;
            if (string.IsNullOrEmpty(address))
                throw JobFailedException.Permanent("handover.not_running", "The application does not run in Aethera",
                    $"No running container here stands for {pair.Former.Name}{(pair.Former.Service is { } s ? $" (service {s})" : "")}. Deploy the application first.", "check");
            foreach (var site in pair.Sites.Where(s => HandoverSteps.Works(before.GetValueOrDefault(s))))
            {
                var headers = new Dictionary<string, string> { ["Host"] = site.Host, ["X-Forwarded-Proto"] = site.Scheme, ["X-Forwarded-Host"] = site.Host };
                var probe = await run.ProbeAsync(new HttpProbeTarget($"http://{address}:{pair.Ports[0]}{site.InnerPath}", Headers: headers), ct);
                if (!HandoverSteps.Works(probe.HttpStatus))
                    throw JobFailedException.Permanent("handover.site_fails", "The site does not work from Aethera",
                        $"{site.Scheme}://{site.Host}{site.Path} answers {before[site]} from Coolify's copy, but the application here answers {(probe.HttpStatus == 0 ? $"nothing ({probe.Detail})" : probe.HttpStatus)} on port {pair.Ports[0]}. No visitor was sent to it.", "check");
            }
        }
    }

    /// <summary>Sends requests through Coolify's proxy until one arrives at the bridge and is answered by the application here.</summary>
    private static async Task WaitForVisitorsAsync(HandoverRun run, HandoverPlan plan, HandoverPair pair, CancellationToken ct)
    {
        var bridge = await run.RequireAsync<ContainerInspectCommand, DockerContainer>(new ContainerInspectCommand(pair.BridgeName), "bridge.inspect", "handover.bridge_failed", ct);
        var address = bridge.Networks.FirstOrDefault(n => pair.Networks.Contains(n.Network) && n.IpAddress.Length > 0)?.IpAddress
                      ?? throw JobFailedException.Permanent("handover.bridge_failed", "The bridge did not start", $"{pair.BridgeName} has no address: {bridge.Status}.", "bridge");
        var served = new HttpProbeTarget($"http://{address}:{HandoverPlanner.HealthPort}/served");
        var deadline = DateTimeOffset.UtcNow + run.Timing.ArrivalTimeout;
        while (true)
        {
            foreach (var site in pair.Sites) await run.VisitAsync(plan, site, ct);
            if ((await run.ProbeAsync(served, ct)).Healthy) return;
            if (DateTimeOffset.UtcNow > deadline)
                throw JobFailedException.Permanent("handover.no_visitors", "No visitor reached the copy in Aethera",
                    $"Coolify's proxy sent nothing to the bridge that arrived at {pair.Target} on port {string.Join(", ", pair.Ports)}. Check that the application listens on that port here too.", "bridge");
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct);
        }
    }

    // ---- back to Coolify ----------------------------------------------------------------------------------------------------------------

    private static async Task RevertAsync(HandoverRun run, AetheraDbContext db, CancellationToken ct)
    {
        var moved = run.App.FormerContainers is { Count: > 0 };
        var plan = await run.PlanAsync(ct);
        if (plan.RevertBlocker is { } blocked) throw JobFailedException.Permanent("handover.blocked", "It cannot go back now", blocked, "check");
        if (plan.State == HandoverState.Coolify) { await run.SayAsync("Coolify's copy already has its place.", ct); return; }
        var started = await HandoverSteps.GiveBackAsync(run, db, run.App, failed: false, ct);
        await run.SayAsync(moved
            ? "Done: Coolify's copy works on its own data again. What was written in Aethera since the switch stays in Aethera's volume."
            : "Done: Coolify's copy serves the visitors again. The one in Aethera still runs.", ct);
        run.Context.SetResult(new { state = "coolify", started });
    }
}
