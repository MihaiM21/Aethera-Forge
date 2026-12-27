using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Infrastructure.Agents;
using Aethera.Infrastructure.Agents.Jobs;
using Aethera.Infrastructure.Jobs;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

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

    /// <summary>Switch although Coolify's copy has data in volumes that is not here.</summary>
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

    /// <summary>Caddy reads the containers anew after an event within a moment, and every 5 seconds in any case.</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(6);

    public TimeSpan ArrivalTimeout { get; init; } = TimeSpan.FromSeconds(45);

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);

    public string Type => JobType;

    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        var sp = context.Services;
        var db = sp.GetRequiredService<AetheraDbContext>();
        var payload = context.GetPayload<HandoverPayload>();
        var app = await db.Workloads.AsNoTracking().FirstOrDefaultAsync(w => w.Id == payload.ApplicationId, cancellationToken)
                  ?? throw JobFailedException.Permanent("application.not_found", "The application no longer exists", failedStep: "start");
        var run = new Run(context, sp.GetRequiredService<IServerTransportResolver>(), app, sp.GetRequiredService<IOptions<AgentGatewayOptions>>().Value.EffectiveImage);
        if (payload.Action == HandoverAction.Switch) await SwitchAsync(run, payload.LeaveData, cancellationToken);
        else await RevertAsync(run, cancellationToken);
    }

    // ---- to Aethera ---------------------------------------------------------------------------------------------------------------------

    private async Task SwitchAsync(Run run, bool leaveData, CancellationToken ct)
    {
        var plan = await run.PlanAsync(ct);
        if (plan.State == HandoverState.Aethera) { await run.SayAsync("The visitors already go to Aethera.", ct); return; }
        var blocked = plan.Blockers.Concat(plan.DataBlocker is { } data && !leaveData ? [data] : []).ToList();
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
            await Task.Delay(Settle, ct);
            await CheckAsync(run, plan, before, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ct.IsCancellationRequested)
        {
            // Coolify's copy has not been touched: taking the helpers away puts everything back. Not cancellable, or half of it would stay.
            await run.SayAsync("The switch did not work out. Going back to Coolify's copy, which never stopped.", CancellationToken.None);
            await RemoveHelpersAsync(run, plan, CancellationToken.None);
            throw;
        }

        foreach (var name in former)
        {
            await run.SayAsync($"Stopping {name}. It is kept for the way back.", ct);
            await run.RequireAsync<ContainerStopCommand, DockerContainer>(new ContainerStopCommand(name, StopTimeout), $"stop.{name}", "handover.stop_failed", ct);
        }

        await run.SayAsync("Done: the application is served by Aethera. Switch off its automatic deployments in Coolify, so that a push does not start the old copy again.", ct);
        run.Context.SetResult(new { state = "aethera", stopped = former });
    }

    /// <summary>Asks the application here directly, before any visitor can reach it: one that hangs or fails would lose them their requests.</summary>
    private static async Task CheckSuccessorsAsync(Run run, HandoverPlan plan, IReadOnlyDictionary<HandoverSite, int> before, CancellationToken ct)
    {
        var containers = await run.ListAsync(ct);
        var network = Engine.Deployments.DeploymentPlanBuilder.EnvironmentNetwork(run.App.EnvironmentId);
        foreach (var pair in plan.Pairs)
        {
            var address = HandoverPlanner.Successor(run.App, pair, containers)?.Networks.FirstOrDefault(n => n.Network == network)?.IpAddress;
            if (string.IsNullOrEmpty(address))
                throw JobFailedException.Permanent("handover.not_running", "The application does not run in Aethera",
                    $"No running container here stands for {pair.Former.Name}{(pair.Former.Service is { } s ? $" (service {s})" : "")}. Deploy the application first.", "check");
            foreach (var site in pair.Sites.Where(s => Works(before.GetValueOrDefault(s))))
            {
                var headers = new Dictionary<string, string> { ["Host"] = site.Host, ["X-Forwarded-Proto"] = site.Scheme, ["X-Forwarded-Host"] = site.Host };
                var probe = await run.ProbeAsync(new HttpProbeTarget($"http://{address}:{pair.Ports[0]}{site.InnerPath}", Headers: headers), ct);
                if (!Works(probe.HttpStatus))
                    throw JobFailedException.Permanent("handover.site_fails", "The site does not work from Aethera",
                        $"{site.Scheme}://{site.Host}{site.Path} answers {before[site]} from Coolify's copy, but the application here answers {(probe.HttpStatus == 0 ? $"nothing ({probe.Detail})" : probe.HttpStatus)} on port {pair.Ports[0]}. No visitor was sent to it.", "check");
            }
        }
    }

    private static bool Works(int status) => status is > 0 and < 500;

    /// <summary>Sends requests through Coolify's proxy until one arrives at the bridge and is answered by the application here.</summary>
    private async Task WaitForVisitorsAsync(Run run, HandoverPlan plan, HandoverPair pair, CancellationToken ct)
    {
        var bridge = await run.RequireAsync<ContainerInspectCommand, DockerContainer>(new ContainerInspectCommand(pair.BridgeName), "bridge.inspect", "handover.bridge_failed", ct);
        var address = bridge.Networks.FirstOrDefault(n => pair.Networks.Contains(n.Network) && n.IpAddress.Length > 0)?.IpAddress
                      ?? throw JobFailedException.Permanent("handover.bridge_failed", "The bridge did not start", $"{pair.BridgeName} has no address: {bridge.Status}.", "bridge");
        var served = new HttpProbeTarget($"http://{address}:{HandoverPlanner.HealthPort}/served");
        var deadline = DateTimeOffset.UtcNow + ArrivalTimeout;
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

    /// <summary>Now only Aethera answers. A site that worked before and fails now is a reason to go back.</summary>
    private static async Task CheckAsync(Run run, HandoverPlan plan, IReadOnlyDictionary<HandoverSite, int> before, CancellationToken ct)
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

    // ---- back to Coolify ----------------------------------------------------------------------------------------------------------------

    private async Task RevertAsync(Run run, CancellationToken ct)
    {
        var containers = await run.ListAsync(ct);
        var names = containers.Where(c => c.Labels.GetValueOrDefault(HandoverPlanner.WorkloadLabel) == run.App.Id.ToString())
            .SelectMany(c => c.Labels.GetValueOrDefault(HandoverPlanner.FormerLabel, "").Split(',', StringSplitOptions.RemoveEmptyEntries)).Distinct().ToList();
        var plan = HandoverPlanner.Build(run.App, containers, deployed: true);
        if (plan.State == HandoverState.Coolify) { await run.SayAsync("The visitors already go to Coolify's copy.", ct); return; }

        // Coolify may have replaced its containers meanwhile: whatever it has now is as good, as long as there is something.
        var existing = plan.Former.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        var start = names.Where(existing.Contains).ToList();
        if (start.Count == 0) start = plan.Former.Where(c => c.Running).Select(c => c.Name).ToList();
        if (start.Count == 0)
            throw JobFailedException.Permanent("handover.former_gone", "Coolify's copy no longer exists", "Its containers were removed. Deploy the application in Coolify again, then go back.", "start");

        foreach (var name in start)
        {
            await run.SayAsync($"Starting {name}.", ct);
            await run.RequireAsync<ContainerStartCommand, DockerContainer>(new ContainerStartCommand(name), $"start.{name}", "handover.start_failed", ct);
        }

        foreach (var name in start)
        {
            var healthy = await run.ProbeAsync(new ContainerHealthProbeTarget(name), ct, retries: 60, successes: 2);
            if (!healthy.Healthy)
                throw JobFailedException.Permanent("handover.start_failed", "Coolify's copy does not come up", $"{name}: {healthy.Detail}. The visitors still go to Aethera.", "start");
        }

        await Task.Delay(Settle, ct);
        await RemoveHelpersAsync(run, plan, ct);
        await run.SayAsync("Done: Coolify's copy serves the visitors again. The one in Aethera still runs.", ct);
        run.Context.SetResult(new { state = "coolify", started = start });
    }

    /// <summary>
    /// The guards go first, so that Coolify's copies count again. Then a check that only those copies pass takes the bridges out of rotation, and only
    /// then do the bridges go, after the requests they still have.
    /// </summary>
    private async Task RemoveHelpersAsync(Run run, HandoverPlan plan, CancellationToken ct)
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
        await Task.Delay(Settle, ct);
        foreach (var name in Of("bridge"))
        {
            await run.TryAsync<ContainerStopCommand, DockerContainer>(new ContainerStopCommand(name, StopTimeout), $"stop.{name}", ct);
            await RemoveAsync(name);
        }

        foreach (var name in Of("leave").Union(leaving.Select(s => s.Name))) await RemoveAsync(name);
    }

    /// <summary>What the Coolify container answers to the request of Caddy's health check, per route; empty unless every route answers the same three times.</summary>
    private static async Task<Dictionary<HandoverRoute, int>> AnswersAsync(Run run, HandoverPair pair, CancellationToken ct)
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

    // ---- talking to the server ----------------------------------------------------------------------------------------------------------

    private sealed class Run(JobContext context, IServerTransportResolver resolver, Workload app, string image)
    {
        private int _step;

        public JobContext Context => context;
        public Workload App => app;
        public string Image => image;

        public ValueTask SayAsync(string line, CancellationToken ct) => context.Log.WriteSystemAsync(line, ct);

        public async Task<IReadOnlyList<DockerContainer>> ListAsync(CancellationToken ct) =>
            await RequireAsync<ContainerListCommand, IReadOnlyList<DockerContainer>>(new ContainerListCommand(), "list", "handover.list_failed", ct);

        public async Task<HandoverPlan> PlanAsync(CancellationToken ct) => HandoverPlanner.Build(app, await ListAsync(ct), app.CurrentDeploymentId is not null);

        public Task<ContainerCreated> CreateAsync(ContainerSpec spec, string step, CancellationToken ct) =>
            RequireAsync<ContainerCreateCommand, ContainerCreated>(new ContainerCreateCommand(spec, PullIfMissing: true, ReplaceExisting: true), $"{step}.{spec.Name}", "handover.bridge_failed", ct);

        public async Task<TResult> RequireAsync<TCommand, TResult>(TCommand command, string step, string code, CancellationToken ct) where TCommand : IServerCommand<TResult>
        {
            var outcome = await TryAsync<TCommand, TResult>(command, step, ct);
            return outcome.Succeeded ? outcome.EnsureSucceeded() : throw ServerJobSupport.Translate(outcome, step, code);
        }

        public async Task<CommandOutcome<TResult>> TryAsync<TCommand, TResult>(TCommand command, string step, CancellationToken ct) where TCommand : IServerCommand<TResult>
        {
            try
            {
                // The same command is sent again on purpose (a probe, a list): each is its own.
                return (await resolver.ExecuteAsync<TCommand, TResult>(app.ServerId, command, ServerJobSupport.Options(context, $"handover.{step}.{Interlocked.Increment(ref _step)}"), ct)).Outcome;
            }
            catch (ServerTransportException ex)
            {
                throw ServerJobSupport.Translate(ex, step);
            }
        }

        public async Task<HealthProbeOutcome> ProbeAsync(ProbeTarget target, CancellationToken ct, int retries = 1, int successes = 1)
        {
            var outcome = await TryAsync<HealthProbeCommand, HealthProbeOutcome>(
                new HealthProbeCommand(target, Timeout: TimeSpan.FromSeconds(10), Interval: TimeSpan.FromSeconds(1), Retries: retries, SuccessThreshold: successes), "probe", ct);
            return outcome.Succeeded ? outcome.EnsureSucceeded() : new HealthProbeOutcome(false, 1, 0, TimeSpan.Zero, outcome.ErrorMessage ?? "the probe failed", null);
        }

        /// <summary>One request to a site through Coolify's proxy, as a visitor makes it. Its status, 0 for no answer.</summary>
        public async Task<int> VisitAsync(HandoverPlan plan, HandoverSite site, CancellationToken ct)
        {
            var port = site.Scheme == "https" ? plan.ProxyPorts.Https : plan.ProxyPorts.Http;
            return (await ProbeAsync(new HttpProbeTarget($"{site.Scheme}://127.0.0.1:{port}{site.Path}", Headers: new Dictionary<string, string> { ["Host"] = site.Host }, InsecureSkipVerify: true), ct)).HttpStatus;
        }

        /// <summary>The status of every site; of several requests, the worst.</summary>
        public async Task<Dictionary<HandoverSite, int>> StatusesAsync(HandoverPlan plan, int requests, CancellationToken ct)
        {
            var result = new Dictionary<HandoverSite, int>();
            foreach (var site in plan.Pairs.SelectMany(p => p.Sites).Distinct())
            {
                var statuses = new List<int>();
                // The first failure decides: visitors are waiting for the same answer.
                for (var i = 0; i < requests && statuses.TrueForAll(Works); i++) statuses.Add(await VisitAsync(plan, site, ct));
                result[site] = statuses.Contains(0) ? 0 : statuses.Max();
            }

            return result;
        }
    }
}
