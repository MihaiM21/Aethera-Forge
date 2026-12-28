using Aethera.Api.Features.Agents;
using Aethera.Api.Features.Jobs;
using Aethera.Api.Features.Resources;
using Aethera.Api.Http;
using Aethera.Api.Http.Errors;
using Aethera.Api.Security;
using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Infrastructure.Handover;
using Aethera.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace Aethera.Api.Features.Imports;

public enum CoolifyPresence
{
    /// <summary>Nothing of Coolify is on the server.</summary>
    None = 0,

    /// <summary>Its containers are.</summary>
    Installed = 1,

    /// <summary>The containers are gone; volumes or archives are left.</summary>
    Leftovers = 2,
}

/// <param name="State">
/// <c>moved</c>: runs in Aethera with its data; <c>idle</c>: stopped, without data; <c>active</c>: may still be in use; <c>unmoved</c>: stopped, with data that is
/// not in Aethera.
/// </param>
/// <param name="NeedsConsent">Something is lost with it: a removal has to name it.</param>
public sealed record CoolifyResourceDto(string Id, string Name, CoolifyResourceState State, bool NeedsConsent, string? Reason, Guid? WorkloadId, string? WorkloadKind, IReadOnlyList<string> Containers);

/// <param name="Copied">Its data is in Aethera and archived. Any other volume is archived before it is deleted.</param>
public sealed record CoolifyVolumeDto(string Name, string? Owner, string? Path, long? SizeBytes, bool Copied);

/// <param name="Platform">Coolify's own containers.</param>
/// <param name="Folders">Folders of the server its containers write to. Aethera never deletes them.</param>
/// <param name="ArchivesPath">Where the archives are on the server.</param>
public sealed record CoolifyRemovalDto(
    CoolifyPresence Presence, IReadOnlyList<CoolifyResourceDto> Resources, IReadOnlyList<string> Platform, IReadOnlyList<CoolifyVolumeDto> Volumes, int Archives, long ArchivesBytes,
    string ArchivesPath, IReadOnlyList<string> Folders, IReadOnlyList<string> Blockers, IReadOnlyList<string> Warnings);

/// <param name="Discard">Identifiers of resources that go although something is lost with them.</param>
public sealed record RemoveCoolifyRequest(List<string>? Discard = null);

/// <param name="Volumes">Names of the volumes to delete.</param>
public sealed record RemoveCoolifyVolumesRequest(List<string>? Volumes = null);

/// <summary>Taking Coolify off a server, in three steps (ADR 0022).</summary>
internal static class CoolifyRemovalEndpoints
{
    private const string ArchivesPath = "/var/lib/aethera/backups/coolify";

    public static void Map(IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/servers/{id:guid}/coolify").WithTags("Imports");
        group.MapGet("/", Get).WithName("getCoolifyRemoval").Produces<CoolifyRemovalDto>()
            .WithSummary("What of Coolify is on this server, and what would be lost with it").WithDescription("Changes nothing.")
            .RequireRead().ProducesProblem(StatusCodes.Status502BadGateway);
        Remove(group.MapPost("/remove", RemoveContainers).WithName("removeCoolify"), "Remove Coolify's containers and networks",
            "A job. Removes Coolify, the containers of its applications and databases, and Aethera's bridges to them. No volume, folder or image is deleted. Refused while Coolify's proxy has ports 80 and 443. A resource that is still in use or has data that is not in Aethera has to be named in `discard`. Needs `?confirm=<server name>`.");
        Remove(group.MapPost("/volumes/remove", RemoveVolumes).WithName("removeCoolifyVolumes"), "Delete volumes Coolify left behind",
            "A job, possible once the containers are removed. A volume whose data was not copied to Aethera is archived first. A volume in use is refused. Needs `?confirm=<server name>`.");
        Remove(group.MapPost("/archives/remove", RemoveArchives).WithName("removeCoolifyArchives"), "Delete the archives of Coolify's volumes",
            "A job, possible once the volumes are deleted. The archives are the last copy of what was in Coolify. Needs `?confirm=<server name>`.");

        static void Remove(RouteHandlerBuilder endpoint, string summary, string description) => endpoint.WithSummary(summary).WithDescription(description)
            .Produces<JobDto>(StatusCodes.Status202Accepted).RequireRole(AetheraPolicies.Admin).RequireScope(Scopes.Admin)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status428PreconditionRequired).ProducesProblem(StatusCodes.Status502BadGateway);
    }

    private static async Task<CoolifyRemovalPlan> PlanAsync(AetheraDbContext db, IServerTransportResolver resolver, Guid id, CancellationToken ct)
    {
        try
        {
            return await CoolifyRemovalReader.ReadAsync(db, resolver, id, ct);
        }
        catch (ServerTransportException ex)
        {
            throw new ApiProblemException(new ApiProblem(StatusCodes.Status502BadGateway, ex.Code, ex.Message));
        }
    }

    private static async Task<Ok<CoolifyRemovalDto>> Get(Guid id, AetheraDbContext db, ICurrentActor actor, IServerTransportResolver resolver, CancellationToken ct)
    {
        await db.GetServerAsync(actor.Org(), id, tracking: false, ct);
        var plan = await PlanAsync(db, resolver, id, ct);
        var left = await db.CoolifyLeftovers.AsNoTracking().Where(l => l.ServerId == id && l.RemovedAt == null).OrderBy(l => l.Owner).ThenBy(l => l.Name).ToListAsync(ct);
        var archives = left.Where(l => l.Kind == CoolifyLeftoverKind.Archive).ToList();
        var volumes = plan.Present
            ? plan.Volumes.Select(v => new CoolifyVolumeDto(v.Name, v.Owner, v.Path, null,
                plan.Resources.Any(r => r.Id == v.ResourceId && r.State == CoolifyResourceState.Moved) && archives.Any(a => a.Source == v.Name))).ToList()
            : left.Where(l => l.Kind == CoolifyLeftoverKind.Volume).Select(l => new CoolifyVolumeDto(l.Name, l.Owner, l.Path, l.SizeBytes, l.Copied)).ToList();
        return TypedResults.Ok(new CoolifyRemovalDto(
            plan.Present ? CoolifyPresence.Installed : left.Count > 0 ? CoolifyPresence.Leftovers : CoolifyPresence.None,
            plan.Resources.Select(r => new CoolifyResourceDto(r.Id, r.Name, r.State, r.NeedsConsent, r.Reason, r.Workload?.Id,
                r.Workload is null ? null : r.Workload is Service ? "service" : "application", r.Containers.Select(c => c.Name.TrimStart('/')).ToList())).ToList(),
            plan.Platform.Select(c => c.Name.TrimStart('/')).ToList(), volumes, archives.Count, archives.Sum(a => a.SizeBytes ?? 0), ArchivesPath, plan.Folders, plan.Blockers, plan.Warnings));
    }

    private static async Task<IResult> RemoveContainers(
        Guid id, RemoveCoolifyRequest? request, string? confirm, AetheraDbContext db, ICurrentActor actor, IServerTransportResolver resolver, IAuditLog audit, IJobQueue queue, CancellationToken ct)
    {
        var server = await db.GetServerAsync(actor.Org(), id, tracking: false, ct);
        var plan = await PlanAsync(db, resolver, id, ct);
        if (!plan.Present) throw new ApiProblemException(ApiProblems.Conflict("coolify.not_there", "There is nothing of Coolify running or stopped on this server."));
        if (plan.Blockers.Count > 0) throw new ApiProblemException(ApiProblems.Conflict("coolify.blocked", string.Join(" ", plan.Blockers)));
        var discard = request?.Discard ?? [];
        var unnamed = plan.Resources.Where(r => r.NeedsConsent && !discard.Contains(r.Id)).ToList();
        if (unnamed.Count > 0)
            throw new ApiProblemException(ApiProblems.Conflict("coolify.in_use", $"Something would be lost with {string.Join(", ", unnamed.Select(r => r.Name))}. Move it to Aethera first, or name it in discard."));
        Confirmation.Require(confirm, server.Name);
        return await QueueAsync(new() { ServerId = id, Step = CoolifyRemovalStep.Containers, Names = discard }, db, actor, audit, queue, ct);
    }

    private static async Task<IResult> RemoveVolumes(
        Guid id, RemoveCoolifyVolumesRequest? request, string? confirm, AetheraDbContext db, ICurrentActor actor, IServerTransportResolver resolver, IAuditLog audit, IJobQueue queue, CancellationToken ct)
    {
        var server = await db.GetServerAsync(actor.Org(), id, tracking: false, ct);
        await RequireGoneAsync(db, resolver, id, ct);
        var names = (request?.Volumes ?? []).Distinct(StringComparer.Ordinal).ToList();
        var known = await db.CoolifyLeftovers.AsNoTracking().Where(l => l.ServerId == id && l.Kind == CoolifyLeftoverKind.Volume && l.RemovedAt == null).Select(l => l.Name).ToListAsync(ct);
        if (names.Count == 0) throw new ApiProblemException(ApiProblems.Validation([FieldError.AtPointer("/volumes", "required", "Name the volumes to delete.")]));
        if (names.Except(known, StringComparer.Ordinal).ToList() is { Count: > 0 } unknown)
            throw new ApiProblemException(ApiProblems.Validation([FieldError.AtPointer("/volumes", "unknown", $"Not a volume Coolify left on this server: {string.Join(", ", unknown)}.")]));
        Confirmation.Require(confirm, server.Name);
        return await QueueAsync(new() { ServerId = id, Step = CoolifyRemovalStep.Volumes, Names = names }, db, actor, audit, queue, ct);
    }

    private static async Task<IResult> RemoveArchives(
        Guid id, string? confirm, AetheraDbContext db, ICurrentActor actor, IServerTransportResolver resolver, IAuditLog audit, IJobQueue queue, CancellationToken ct)
    {
        var server = await db.GetServerAsync(actor.Org(), id, tracking: false, ct);
        await RequireGoneAsync(db, resolver, id, ct);
        if (await db.CoolifyLeftovers.AnyAsync(l => l.ServerId == id && l.Kind == CoolifyLeftoverKind.Volume && l.RemovedAt == null, ct))
            throw new ApiProblemException(ApiProblems.Conflict("coolify.volumes_first", "Volumes of Coolify are still on the server. Delete those first: the archives are the last copy."));
        Confirmation.Require(confirm, server.Name);
        return await QueueAsync(new() { ServerId = id, Step = CoolifyRemovalStep.Archives }, db, actor, audit, queue, ct);
    }

    private static async Task RequireGoneAsync(AetheraDbContext db, IServerTransportResolver resolver, Guid id, CancellationToken ct)
    {
        if ((await PlanAsync(db, resolver, id, ct)).Present)
            throw new ApiProblemException(ApiProblems.Conflict("coolify.still_there", "Coolify's containers are still on the server. Remove them first."));
    }

    private static async Task<IResult> QueueAsync(CoolifyRemovalPayload payload, AetheraDbContext db, ICurrentActor actor, IAuditLog audit, IJobQueue queue, CancellationToken ct)
    {
        var job = await queue.EnqueueAsync(new JobRequest(CoolifyRemovalJobHandler.JobType, payload)
        {
            OrganizationId = actor.Org(), Resource = new JobResource("server", payload.ServerId), LockKey = CoolifyRemovalJobHandler.LockKey(payload.ServerId), MaxAttempts = 1,
        }, ct);
        await audit.RecordAsync("server.coolify_removal_requested", "server", payload.ServerId, new { jobId = job.Id, step = payload.Step.ToString().ToLowerInvariant(), names = payload.Names }, ct);
        var dto = await JobMapper.ToDtoWithPositionAsync(db, job, ct);
        return Results.Accepted(dto.Links.Self, dto);
    }
}
