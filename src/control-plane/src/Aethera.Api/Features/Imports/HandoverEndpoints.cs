using Aethera.Api.Features.Agents;
using Aethera.Api.Features.Jobs;
using Aethera.Api.Features.Resources;
using Aethera.Api.Http;
using Aethera.Api.Http.Errors;
using Aethera.Api.Security;
using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Infrastructure.Deployments;
using Aethera.Infrastructure.Handover;
using Aethera.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace Aethera.Api.Features.Imports;

public sealed record FormerContainerDto(string Name, string? Service, string Image, bool Running, bool Routed, IReadOnlyList<string> DataPaths);

/// <param name="Path">Where the application sees it.</param>
/// <param name="SizeBytes">Null when the server did not say.</param>
public sealed record HandoverVolumeDto(string? Service, string Path, string Source, long? SizeBytes);

/// <param name="State">
/// <c>coolify</c>: Coolify's copy is the one in use; <c>aethera</c>: the one here is; <c>unfinished</c>: a switch is under way or stopped half way, run
/// either action again.
/// </param>
/// <param name="CanSwitch">Nothing is in the way, except perhaps <paramref name="Data"/>.</param>
/// <param name="Data">Set when Coolify's copy keeps data that cannot be copied: a switch then needs <c>leaveData</c>.</param>
/// <param name="Volumes">What a switch copies. The copy in Coolify is stopped for as long as that takes.</param>
/// <param name="RevertBlocker">Why going back to Coolify's copy is not possible now; null when it is.</param>
/// <param name="Ports">Ports of the server that Coolify opens for it; a switch that copies data opens them here, unless <c>publishPorts</c> is false.</param>
public sealed record HandoverDto(
    HandoverState State, bool CanSwitch, IReadOnlyList<string> Blockers, string? Data, IReadOnlyList<string> Warnings, IReadOnlyList<string> Sites,
    IReadOnlyList<FormerContainerDto> Former, IReadOnlyList<HandoverVolumeDto> Volumes, IReadOnlyList<int> Ports, string? RevertBlocker = null);

/// <param name="LeaveData">Leave behind what cannot be copied.</param>
/// <param name="CopyData">False: an application starts with what it has here and leaves the volumes of Coolify's copy alone. Default true; a service always takes its data.</param>
/// <param name="PublishPorts">Open the ports of the server that Coolify opens for it. Default true. Only matters when data is copied or for a service.</param>
public sealed record SwitchHandoverRequest(bool? LeaveData = null, bool? CopyData = null, bool? PublishPorts = null);

/// <summary>Moving what was imported from Coolify, one application or database at a time (ADR 0019 and 0020).</summary>
internal static class HandoverEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        MapKind(api, "applications", "Application",
            "Coolify's proxy first gets one more copy of the site that forwards here, then its own copy leaves the rotation, and only when the site answers from here is that copy stopped (and kept). The site is not interrupted. When the copy keeps data in volumes, the switch is a deployment: visitors wait while the copy is stopped and its volumes are archived and unpacked here.",
            "Starts Coolify's containers again, waits until they are healthy and takes the bridge away. The application in Aethera keeps running, unless its data was moved: then it is stopped. Data written here meanwhile stays here.");
        MapKind(api, "services", "Service",
            "A deployment: when the image is ready, Coolify's container is stopped (and kept), its volumes are archived and unpacked here, and the service starts on them under the host name and the port it had. Coolify's volumes are never written. When it does not come up here, Coolify's container is started again.",
            "Stops the service here and starts Coolify's container on its own data. Data written here meanwhile stays here.");
    }

    private static void MapKind(IEndpointRouteBuilder api, string path, string kind, string switching, string reverting)
    {
        var group = api.MapGroup($"/{path}/{{id:guid}}/handover").WithTags("Imports");
        group.MapGet("/", Get).WithName($"get{kind}Handover").Produces<HandoverDto>()
            .WithSummary("Which copy is in use, the one in Coolify or the one here, and what is in the way of moving it")
            .RequireRead().ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status502BadGateway);
        group.MapPost("/switch", Switch).WithName($"switch{kind}Handover").Produces<JobDto>(StatusCodes.Status202Accepted)
            .WithSummary("Take over from Coolify's copy").WithDescription("A job. " + switching + " If it does not work from here, everything goes back by itself.")
            .RequireRole(AetheraPolicies.Admin).RequireScope(Scopes.Admin).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status502BadGateway);
        group.MapPost("/revert", Revert).WithName($"revert{kind}Handover").Produces<JobDto>(StatusCodes.Status202Accepted)
            .WithSummary("Go back to Coolify's copy").WithDescription("A job. " + reverting)
            .RequireRole(AetheraPolicies.Admin).RequireScope(Scopes.Admin).ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<Workload> FindAsync(AetheraDbContext db, ICurrentActor actor, HttpContext http, Guid id, CancellationToken ct)
    {
        var services = http.Request.Path.Value!.Contains("/services/", StringComparison.OrdinalIgnoreCase);
        Workload app = services
            ? await db.ServicesOf(actor.Org()).AsNoTracking().Include(a => a.Volumes).FirstOrDefaultAsync(a => a.Id == id, ct) ?? throw new ApiProblemException(ApiProblems.NotFound("service", id))
            : await db.ApplicationsOf(actor.Org()).AsNoTracking().Include(a => a.Volumes).FirstOrDefaultAsync(a => a.Id == id, ct) ?? throw new ApiProblemException(ApiProblems.NotFound("application", id));
        return app is { ImportedFrom: CoolifyImportEndpoints.SourceName, ImportedId: not null } ? app
            : throw new ApiProblemException(ApiProblems.Conflict("handover.not_imported", $"This {(services ? "service" : "application")} was not imported from Coolify."));
    }

    private static string KindOf(Workload workload) => workload is Service ? "service" : "application";

    private static async Task<HandoverPlan> PlanAsync(IServerTransportResolver resolver, Workload app, CancellationToken ct)
    {
        try
        {
            var listed = await resolver.ExecuteAsync<ContainerListCommand, IReadOnlyList<DockerContainer>>(
                app.ServerId, new ContainerListCommand(), CommandOptions.For($"handover:{Guid.NewGuid():N}"), ct);
            if (!listed.Outcome.Succeeded)
                throw new ApiProblemException(new ApiProblem(StatusCodes.Status502BadGateway, "handover.list_failed", listed.Outcome.ErrorMessage ?? "The containers of the server could not be read."));
            return HandoverPlanner.Build(app, listed.Outcome.EnsureSucceeded(), app.CurrentDeploymentId is not null);
        }
        catch (ServerTransportException ex)
        {
            throw new ApiProblemException(new ApiProblem(StatusCodes.Status502BadGateway, ex.Code, ex.Message));
        }
    }

    private static async Task<Ok<HandoverDto>> Get(
        Guid id, AetheraDbContext db, ICurrentActor actor, HttpContext http, IServerTransportResolver resolver, CancellationToken ct)
    {
        var app = await FindAsync(db, actor, http, id, ct);
        var plan = await PlanAsync(resolver, app, ct);
        var sizes = plan.Volumes.Count == 0 ? [] : await SizesAsync(resolver, app, ct);
        return TypedResults.Ok(new HandoverDto(
            plan.State, plan.State != HandoverState.Aethera && plan.Blockers.Count == 0, plan.Blockers, plan.DataBlocker, plan.Warnings,
            plan.Pairs.SelectMany(p => p.Sites).Select(s => $"{s.Scheme}://{s.Host}{(s.Path == "/" ? "" : s.Path)}").Distinct().ToList(),
            plan.Former.Select(c => new FormerContainerDto(c.Name, c.Service, c.Image, c.Running, c.Routed, c.DataPaths)).ToList(),
            plan.Volumes.Select(v => new HandoverVolumeDto(v.Service, v.Path, v.Source, sizes.TryGetValue(v.Source, out var size) ? size : null)).ToList(),
            plan.State == HandoverState.Aethera ? [] : plan.Ports.Select(p => p.HostPort).ToList(), plan.RevertBlocker));
    }

    /// <summary>How large the volumes are: how long the copy takes depends on it. Not knowing is no reason to fail.</summary>
    private static async Task<Dictionary<string, long>> SizesAsync(IServerTransportResolver resolver, Workload app, CancellationToken ct)
    {
        try
        {
            var listed = await resolver.ExecuteAsync<VolumeListCommand, IReadOnlyList<DockerVolume>>(
                app.ServerId, new VolumeListCommand(IncludeSizes: true), CommandOptions.For($"handover-sizes:{Guid.NewGuid():N}"), ct);
            return listed.Outcome.Succeeded
                ? listed.Outcome.EnsureSucceeded().Where(v => v.SizeBytes >= 0).DistinctBy(v => v.Name).ToDictionary(v => v.Name, v => v.SizeBytes, StringComparer.Ordinal) : [];
        }
        catch (ServerTransportException)
        {
            return [];
        }
    }

    private static async Task<IResult> Switch(
        Guid id, SwitchHandoverRequest? request, AetheraDbContext db, ICurrentActor actor, HttpContext http, IServerTransportResolver resolver, IAuditLog audit, IJobQueue queue,
        DeploymentService deployments, CancellationToken ct)
    {
        var app = await FindAsync(db, actor, http, id, ct);
        var plan = await PlanAsync(resolver, app, ct);
        if (plan.State == HandoverState.Aethera)
            throw new ApiProblemException(ApiProblems.Conflict("handover.already_switched", app is Service ? "It already runs here with its data." : "The visitors already go to Aethera."));
        if (plan.Blockers.Count > 0) throw new ApiProblemException(ApiProblems.Conflict("handover.blocked", string.Join(" ", plan.Blockers)));
        var leaveData = request?.LeaveData == true;
        if (plan.DataBlocker is { } data && !leaveData) throw new ApiProblemException(ApiProblems.Conflict("handover.data", data));

        var copies = app is Service || plan.Volumes.Count > 0 && request?.CopyData != false;
        if (!copies)
        {
            if (app.FormerContainers is { Count: > 0 })
                throw new ApiProblemException(ApiProblems.Conflict("handover.unfinished", "A move of its data stopped half way. Finish it, or go back to Coolify first."));
            return await QueueAsync(app, new HandoverPayload { ApplicationId = id, Action = HandoverAction.Switch, LeaveData = leaveData || request?.CopyData == false }, db, actor, audit, queue, ct);
        }

        var queued = await deployments.TakeOverAsync(id, new DataTakeoverRequest { LeaveData = leaveData, PublishPorts = request?.PublishPorts != false }, ct);
        await audit.RecordAsync($"{KindOf(app)}.handover_switch_requested", KindOf(app), app.Id,
            new { jobId = queued.JobId, deploymentId = queued.Deployment.Id, copyData = true, leaveData, publishPorts = request?.PublishPorts != false }, ct);
        return await AcceptedAsync(db, await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == queued.JobId, ct), ct);
    }

    private static async Task<IResult> Revert(
        Guid id, AetheraDbContext db, ICurrentActor actor, HttpContext http, IServerTransportResolver resolver, IAuditLog audit, IJobQueue queue, CancellationToken ct)
    {
        var app = await FindAsync(db, actor, http, id, ct);
        if ((await PlanAsync(resolver, app, ct)).RevertBlocker is { } blocked) throw new ApiProblemException(ApiProblems.Conflict("handover.blocked", blocked));
        return await QueueAsync(app, new HandoverPayload { ApplicationId = id, Action = HandoverAction.Revert }, db, actor, audit, queue, ct);
    }

    private static async Task<IResult> QueueAsync(
        Workload app, HandoverPayload payload, AetheraDbContext db, ICurrentActor actor, IAuditLog audit, IJobQueue queue, CancellationToken ct)
    {
        var job = await queue.EnqueueAsync(new JobRequest(HandoverJobHandler.JobType, payload)
        {
            OrganizationId = actor.Org(), Resource = new JobResource(KindOf(app), app.Id), LockKey = DeploymentService.LockKey(app.Id), MaxAttempts = 1,
        }, ct);
        await audit.RecordAsync($"{KindOf(app)}.handover_{(payload.Action == HandoverAction.Switch ? "switch" : "revert")}_requested",
            KindOf(app), app.Id, new { jobId = job.Id, payload.LeaveData }, ct);
        return await AcceptedAsync(db, job, ct);
    }

    private static async Task<IResult> AcceptedAsync(AetheraDbContext db, Job job, CancellationToken ct)
    {
        var dto = await JobMapper.ToDtoWithPositionAsync(db, job, ct);
        return Results.Accepted(dto.Links.Self, dto);
    }
}
