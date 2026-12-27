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

/// <param name="State"><c>coolify</c>: visitors go to Coolify's copy; <c>aethera</c>: to this application; <c>unfinished</c>: a switch stopped half way, run either action again.</param>
/// <param name="CanSwitch">Nothing is in the way, except perhaps <paramref name="Data"/>.</param>
/// <param name="Data">Set when Coolify's copy keeps data that is not in Aethera: a switch then needs <c>leaveData</c>.</param>
public sealed record HandoverDto(
    HandoverState State, bool CanSwitch, IReadOnlyList<string> Blockers, string? Data, IReadOnlyList<string> Warnings, IReadOnlyList<string> Sites,
    IReadOnlyList<FormerContainerDto> Former);

public sealed record SwitchHandoverRequest(bool? LeaveData = null);

/// <summary>Moving the visitors of an application that was imported from Coolify, one application at a time (ADR 0019).</summary>
internal static class HandoverEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/applications/{id:guid}/handover").WithTags("Imports");
        group.MapGet("/", Get).WithName("getApplicationHandover").Produces<HandoverDto>()
            .WithSummary("Where the visitors of an imported application go, and what is in the way of moving them")
            .RequireRead().ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status502BadGateway);
        group.MapPost("/switch", Switch).WithName("switchApplicationHandover").Produces<JobDto>(StatusCodes.Status202Accepted)
            .WithSummary("Send the visitors to Aethera")
            .WithDescription("A job. Coolify's proxy first gets one more copy of the site that forwards here, then its own copy leaves the rotation, and only when the site answers from here is that copy stopped (and kept). The site is not interrupted. If the site does not work from here, everything goes back by itself.")
            .RequireRole(AetheraPolicies.Admin).RequireScope(Scopes.Admin).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status502BadGateway);
        group.MapPost("/revert", Revert).WithName("revertApplicationHandover").Produces<JobDto>(StatusCodes.Status202Accepted)
            .WithSummary("Send the visitors back to Coolify's copy")
            .WithDescription("A job: starts Coolify's containers again, waits until they are healthy and takes the bridge away. The application in Aethera keeps running. Data written here meanwhile stays here.")
            .RequireRole(AetheraPolicies.Admin).RequireScope(Scopes.Admin).ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<Application> FindAsync(AetheraDbContext db, ICurrentActor actor, Guid id, CancellationToken ct)
    {
        var app = await db.ApplicationsOf(actor.Org()).AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct)
                  ?? throw new ApiProblemException(ApiProblems.NotFound("application", id));
        return app is { ImportedFrom: CoolifyImportEndpoints.SourceName, ImportedId: not null } ? app
            : throw new ApiProblemException(ApiProblems.Conflict("handover.not_imported", "This application was not imported from Coolify."));
    }

    private static async Task<HandoverPlan> PlanAsync(IServerTransportResolver resolver, Application app, CancellationToken ct)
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

    private static async Task<Ok<HandoverDto>> Get(Guid id, AetheraDbContext db, ICurrentActor actor, IServerTransportResolver resolver, CancellationToken ct)
    {
        var plan = await PlanAsync(resolver, await FindAsync(db, actor, id, ct), ct);
        return TypedResults.Ok(new HandoverDto(
            plan.State, plan.State != HandoverState.Aethera && plan.Blockers.Count == 0, plan.Blockers, plan.DataBlocker, plan.Warnings,
            plan.Pairs.SelectMany(p => p.Sites).Select(s => $"{s.Scheme}://{s.Host}{(s.Path == "/" ? "" : s.Path)}").Distinct().ToList(),
            plan.Former.Select(c => new FormerContainerDto(c.Name, c.Service, c.Image, c.Running, c.Routed, c.DataPaths)).ToList()));
    }

    private static async Task<IResult> Switch(
        Guid id, SwitchHandoverRequest? request, AetheraDbContext db, ICurrentActor actor, IServerTransportResolver resolver, IAuditLog audit, IJobQueue queue, CancellationToken ct)
    {
        var app = await FindAsync(db, actor, id, ct);
        var plan = await PlanAsync(resolver, app, ct);
        if (plan.State == HandoverState.Aethera) throw new ApiProblemException(ApiProblems.Conflict("handover.already_switched", "The visitors already go to Aethera."));
        if (plan.Blockers.Count > 0) throw new ApiProblemException(ApiProblems.Conflict("handover.blocked", string.Join(" ", plan.Blockers)));
        if (plan.DataBlocker is { } data && request?.LeaveData != true) throw new ApiProblemException(ApiProblems.Conflict("handover.data", data));
        return await QueueAsync(app, new HandoverPayload { ApplicationId = id, Action = HandoverAction.Switch, LeaveData = request?.LeaveData == true }, db, actor, audit, queue, ct);
    }

    private static async Task<IResult> Revert(Guid id, AetheraDbContext db, ICurrentActor actor, IAuditLog audit, IJobQueue queue, CancellationToken ct) =>
        await QueueAsync(await FindAsync(db, actor, id, ct), new HandoverPayload { ApplicationId = id, Action = HandoverAction.Revert }, db, actor, audit, queue, ct);

    private static async Task<IResult> QueueAsync(
        Application app, HandoverPayload payload, AetheraDbContext db, ICurrentActor actor, IAuditLog audit, IJobQueue queue, CancellationToken ct)
    {
        var job = await queue.EnqueueAsync(new JobRequest(HandoverJobHandler.JobType, payload)
        {
            OrganizationId = actor.Org(), Resource = new JobResource("application", app.Id), LockKey = DeploymentService.LockKey(app.Id), MaxAttempts = 1,
        }, ct);
        await audit.RecordAsync(payload.Action == HandoverAction.Switch ? "application.handover_switch_requested" : "application.handover_revert_requested",
            "application", app.Id, new { jobId = job.Id, payload.LeaveData }, ct);
        var dto = await JobMapper.ToDtoWithPositionAsync(db, job, ct);
        return Results.Accepted(dto.Links.Self, dto);
    }
}
