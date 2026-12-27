using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Infrastructure.Agents;
using Aethera.Infrastructure.Agents.Jobs;
using Aethera.Infrastructure.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Aethera.Infrastructure.Handover;

/// <summary>How long a handover waits for Coolify's proxy.</summary>
/// <param name="Settle">Caddy reads the containers anew after an event within a moment, and every 5 seconds in any case.</param>
/// <param name="ArrivalTimeout">For the first visitor to arrive at the bridge.</param>
public sealed record HandoverTiming(TimeSpan Settle, TimeSpan ArrivalTimeout)
{
    public static readonly HandoverTiming Default = new(TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(45));
}

/// <summary>The commands of one handover to the server of its workload.</summary>
internal sealed class HandoverRun(JobContext context, IServerTransportResolver resolver, Workload app, string image, HandoverTiming timing)
{
    /// <summary>
    /// The agent answers a key it knows with what it answered before. One job can have several runs (the copy, joining the networks, the way back)
    /// and several attempts, and each has to see the server as it is now.
    /// </summary>
    private readonly string _keys = Guid.NewGuid().ToString("N")[^12..];

    private int _step;

    public static HandoverRun For(JobContext context, Workload app) => new(
        context, context.Services.GetRequiredService<IServerTransportResolver>(), app,
        context.Services.GetRequiredService<IOptions<AgentGatewayOptions>>().Value.EffectiveImage, context.Services.GetRequiredService<HandoverTiming>());

    public JobContext Context => context;
    public Workload App => app;
    public string Image => image;
    public HandoverTiming Timing => timing;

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
            // The same command is sent again on purpose (a probe, a list): each is its own, also in another attempt of the job.
            return (await resolver.ExecuteAsync<TCommand, TResult>(app.ServerId, command,
                ServerJobSupport.Options(context, $"handover.{_keys}.{step}.{Interlocked.Increment(ref _step)}"), ct)).Outcome;
        }
        catch (ServerTransportException ex)
        {
            throw ServerJobSupport.Translate(ex, step);
        }
    }

    /// <summary>
    /// For work that takes long and must not run twice at the same time: a job that is taken up again after a crash waits for the command its first
    /// run sent, instead of sending another. What it prints goes to the job's log.
    /// </summary>
    public async Task<TResult> RequireLongAsync<TCommand, TResult>(TCommand command, string step, string code, CancellationToken ct) where TCommand : IServerCommand<TResult>
    {
        try
        {
            var outcome = (await resolver.ExecuteAsync<TCommand, TResult>(app.ServerId, command, new CommandOptions
            {
                IdempotencyKey = context.IdempotencyKey($"handover.{step}"), JobId = context.JobId, OrganizationId = context.Job.OrganizationId, ActorUserId = context.Job.CreatedBy,
                OnLog = entry => context.Log.WriteAsync(entry.Stream, entry.Text).AsTask().GetAwaiter().GetResult(),
            }, ct)).Outcome;
            return outcome.Succeeded ? outcome.EnsureSucceeded() : throw ServerJobSupport.Translate(outcome, step, code);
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
            for (var i = 0; i < requests && statuses.TrueForAll(HandoverSteps.Works); i++) statuses.Add(await VisitAsync(plan, site, ct));
            result[site] = statuses.Contains(0) ? 0 : statuses.Max();
        }

        return result;
    }
}
