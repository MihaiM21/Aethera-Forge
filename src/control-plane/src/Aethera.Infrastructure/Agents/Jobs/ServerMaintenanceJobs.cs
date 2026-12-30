using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Engine.Deployments;
using Aethera.Infrastructure.Jobs;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Aethera.Infrastructure.Agents.Jobs;

/// <summary>Payload of <c>server.prune</c>: ids and flags only.</summary>
public sealed class ServerPrunePayload
{
    public Guid ServerId { get; set; }
    public bool StoppedContainers { get; set; }
    public bool DanglingImages { get; set; }
    public bool UnusedImages { get; set; }
    public bool UnusedNetworks { get; set; }
    public bool BuildCache { get; set; }

    /// <summary>Destructive: the API only sets it after the user confirmed by name (ADR 0002 "SystemPrune").</summary>
    public bool Volumes { get; set; }

    public int? OlderThanHours { get; set; }

    /// <summary>
    /// Nobody chose this one: the schedule did. On a server with containers of something else it only touches what is Aethera's
    /// (<see cref="OwnLeftovers"/>).
    /// </summary>
    public bool Scheduled { get; set; }
}

/// <summary>Payload of <c>server.discovery_refresh</c>.</summary>
public sealed class ServerRefreshPayload
{
    public Guid ServerId { get; set; }
}

internal static class ServerJobSupport
{
    /// <summary>Maps a transport failure to a job failure: unavailable agents are retried, everything else is deterministic.</summary>
    public static JobFailedException Translate(ServerTransportException ex, string step) =>
        ex.Transient
            ? JobFailedException.Transient(ex.Code, "The server could not be reached", ex.Message, step, ex)
            : JobFailedException.Permanent(ex.Code, "The agent could not run the command", ex.Message, step, ex);

    public static JobFailedException Translate<T>(CommandOutcome<T> outcome, string step, string code)
    {
        var mapped = outcome.ErrorCode switch
        {
            CommandErrorCode.OutOfDisk => "server.out_of_disk",
            CommandErrorCode.DockerUnavailable => "docker.unavailable",
            _ => code,
        };
        var detail = outcome.ErrorMessage ?? outcome.Status.ToString();
        return outcome.ErrorCode == CommandErrorCode.DockerUnavailable
            ? JobFailedException.Transient(mapped, "The command failed on the server", detail, step)
            : JobFailedException.Permanent(mapped, "The command failed on the server", detail, step);
    }

    public static CommandOptions Options(JobContext context, string step) => new()
    {
        IdempotencyKey = context.IdempotencyKey(step), JobId = context.JobId, OrganizationId = context.Job.OrganizationId, ActorUserId = context.Job.CreatedBy,
    };
}

/// <summary>
/// <c>server.prune</c> (ADR 0004 maintenance, lock key <c>server:&lt;id&gt;:maintenance</c>): a <c>docker system prune</c> with explicit
/// scopes through the agent. Images that are rollback points of deployments on the server are always passed as <c>keep</c>, so pruning can
/// never remove the image a rollback needs. The scheduled one spares what belongs to others (<see cref="OwnLeftovers"/>).
/// </summary>
public sealed class ServerPruneJobHandler : IJobHandler
{
    public const string JobType = "server.prune";

    /// <summary>The images of a release (<c>.github/workflows/release.yml</c>), next to each other in one registry.</summary>
    private static readonly string[] ReleaseImages = ["control-plane", "agent", "updater"];

    public string Type => JobType;

    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        var payload = context.GetPayload<ServerPrunePayload>();
        var command = new SystemPruneCommand(
            payload.StoppedContainers, payload.DanglingImages, payload.UnusedImages, payload.UnusedNetworks, payload.BuildCache, payload.Volumes,
            payload.OlderThanHours is { } hours and > 0 ? TimeSpan.FromHours(hours) : null, await RollbackImagesAsync(context, payload.ServerId, cancellationToken));
        if (!command.AnyScope) throw JobFailedException.Permanent("server.prune_no_scope", "Nothing to prune", "At least one prune scope must be selected.", "prune");

        if (payload.Scheduled)
        {
            var containers = (await RunAsync<ContainerListCommand, IReadOnlyList<DockerContainer>>(context, payload.ServerId, new ContainerListCommand(), "prune.containers", cancellationToken))
                .Outcome.EnsureSucceeded();
            if (OwnLeftovers.Others(containers) is { Count: > 0 } others)
            {
                await PruneOwnAsync(context, payload, containers, others, command, cancellationToken);
                return;
            }
        }

        await context.Log.WriteSystemAsync("Pruning the server with the selected scopes.", cancellationToken);
        var resolved = await RunAsync<SystemPruneCommand, PruneOutcome>(context, payload.ServerId, command, "prune", cancellationToken);
        var result = resolved.Outcome.EnsureSucceeded();
        await context.Log.WriteSystemAsync($"Removed {result.Deleted.Count} object(s), reclaimed {result.SpaceReclaimedBytes} bytes.", cancellationToken);
        context.SetResult(new { deleted = result.Deleted.Count, spaceReclaimedBytes = result.SpaceReclaimedBytes, transport = resolved.Transport.ToString().ToLowerInvariant(), fallback = resolved.UsedFallback });
    }

    /// <summary>Removes one by one what is Aethera's. The build cache is shared by everything that builds on the server, so it stays.</summary>
    private static async Task PruneOwnAsync(
        JobContext context, ServerPrunePayload payload, IReadOnlyList<DockerContainer> containers, IReadOnlyList<DockerContainer> others, SystemPruneCommand command, CancellationToken ct)
    {
        await context.Log.WriteSystemAsync(
            $"{others.Count} container(s) on this server are not Aethera's ({string.Join(", ", others.Take(3).Select(c => c.Name.TrimStart('/')))}{(others.Count > 3 ? ", ..." : "")}): " +
            "only Aethera's own unused images and networks are removed. The build cache is shared and stays.", ct);
        var cutoff = command.OlderThan is { } age ? context.Services.GetRequiredService<IClock>().UtcNow - age : (DateTimeOffset?)null;
        var deleted = 0;
        var reclaimed = 0L;

        if (command.UnusedImages || command.DanglingImages)
        {
            var own = await OwnThingsAsync(context, payload.ServerId, command.KeepImages ?? [], ct);
            var images = (await RunAsync<ImageListCommand, IReadOnlyList<DockerImage>>(context, payload.ServerId, new ImageListCommand(), "prune.images", ct)).Outcome.EnsureSucceeded();
            foreach (var (image, names) in OwnLeftovers.Images(images, containers, own, cutoff))
            {
                var removed = 0;
                foreach (var name in names)
                    if (await TryAsync(context, payload.ServerId, new ImageRemoveCommand(name), $"prune.image.{name}", ct)) removed++;
                deleted += removed;
                if (removed > 0 && removed >= image.RepoTags.Count) reclaimed += image.SizeBytes;
            }
        }

        if (command.UnusedNetworks)
        {
            var networks = (await RunAsync<NetworkListCommand, IReadOnlyList<DockerNetwork>>(context, payload.ServerId, new NetworkListCommand(), "prune.networks", ct)).Outcome.EnsureSucceeded();
            foreach (var network in OwnLeftovers.Networks(networks, containers, cutoff))
                if (await TryAsync(context, payload.ServerId, new NetworkRemoveCommand(network.Name), $"prune.network.{network.Name}", ct)) deleted++;
        }

        await context.Log.WriteSystemAsync($"Removed {deleted} object(s), reclaimed {reclaimed} bytes.", ct);
        context.SetResult(new { deleted, spaceReclaimedBytes = reclaimed, onlyOwn = true });
    }

    private static async Task<ResolvedOutcome<TResult>> RunAsync<TCommand, TResult>(JobContext context, Guid serverId, TCommand command, string step, CancellationToken ct)
        where TCommand : ServerCommand<TResult>
    {
        try
        {
            var resolved = await context.Services.GetRequiredService<IServerTransportResolver>()
                .ExecuteAsync<TCommand, TResult>(serverId, command, ServerJobSupport.Options(context, step), ct);
            return resolved.Outcome.Succeeded ? resolved : throw ServerJobSupport.Translate(resolved.Outcome, "prune", "server.prune_failed");
        }
        catch (ServerTransportException ex)
        {
            throw ServerJobSupport.Translate(ex, "prune");
        }
    }

    /// <summary>Docker refuses what is in use after all. That is no reason to leave the rest.</summary>
    private static async Task<bool> TryAsync<TCommand>(JobContext context, Guid serverId, TCommand command, string step, CancellationToken ct) where TCommand : ServerCommand<Unit>
    {
        try
        {
            return (await context.Services.GetRequiredService<IServerTransportResolver>()
                .ExecuteAsync<TCommand, Unit>(serverId, command, ServerJobSupport.Options(context, step), ct)).Outcome.Succeeded;
        }
        catch (ServerTransportException ex)
        {
            throw ServerJobSupport.Translate(ex, "prune");
        }
    }

    private static async Task<OwnThings> OwnThingsAsync(JobContext context, Guid serverId, IReadOnlyList<string> keep, CancellationToken ct)
    {
        var db = context.Services.GetRequiredService<AetheraDbContext>();
        var refs = await db.Deployments.AsNoTracking().Where(d => d.ServerId == serverId && d.ImageRef != null).Select(d => d.ImageRef!).Distinct().ToListAsync(ct);
        var workloads = await db.Workloads.AsNoTracking().Where(w => w.ServerId == serverId).Select(w => new { w.Id, w.Slug }).ToListAsync(ct);
        var agent = context.Services.GetRequiredService<IOptions<AgentGatewayOptions>>().Value.EffectiveImage;
        return new(refs.ToHashSet(StringComparer.Ordinal), keep.ToHashSet(StringComparer.Ordinal),
            workloads.Select(w => DeploymentPlanBuilder.ComposeProjectName(w.Slug, w.Id)).ToHashSet(StringComparer.Ordinal),
            agent.LastIndexOf('/') is > 0 and var slash ? [.. ReleaseImages.Select(name => $"{agent[..slash]}/{name}")] : []);
    }

    private static async Task<IReadOnlyList<string>> RollbackImagesAsync(JobContext context, Guid serverId, CancellationToken cancellationToken)
    {
        var db = context.Services.GetRequiredService<AetheraDbContext>();
        return await db.Deployments.AsNoTracking()
            .Where(d => d.ServerId == serverId && d.IsRollbackPoint && d.PreviewId == null && d.ImageRef != null)
            .Select(d => d.ImageRef!).Distinct().ToListAsync(cancellationToken);
    }
}

/// <summary><c>server.discovery_refresh</c>: asks the agent to re-run discovery (spec section 55); the fresh report is stored like any other.</summary>
public sealed class ServerDiscoveryRefreshJobHandler : IJobHandler
{
    public const string JobType = "server.discovery_refresh";

    public string Type => JobType;

    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        var payload = context.GetPayload<ServerRefreshPayload>();
        var resolver = context.Services.GetRequiredService<IServerTransportResolver>();
        ResolvedOutcome<DiscoveryInfo> resolved;
        try
        {
            resolved = await resolver.ExecuteAsync<DiscoveryRefreshCommand, DiscoveryInfo>(payload.ServerId, new DiscoveryRefreshCommand(), ServerJobSupport.Options(context, "discovery"), cancellationToken);
        }
        catch (ServerTransportException ex)
        {
            throw ServerJobSupport.Translate(ex, "discovery");
        }

        if (!resolved.Outcome.Succeeded) throw ServerJobSupport.Translate(resolved.Outcome, "discovery", "server.discovery_failed");
        var info = resolved.Outcome.EnsureSucceeded();
        await context.Log.WriteSystemAsync($"Discovery refreshed: {info.Containers.Count} container(s), {info.Volumes.Count} volume(s), {info.Networks.Count} network(s).", cancellationToken);
        context.SetResult(new { containers = info.Containers.Count, volumes = info.Volumes.Count, networks = info.Networks.Count });
    }
}
