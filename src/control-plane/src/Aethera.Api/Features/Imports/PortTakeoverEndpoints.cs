using Aethera.Api.Features.Agents;
using Aethera.Api.Features.Jobs;
using Aethera.Api.Features.Resources;
using Aethera.Api.Features.Resources.DomainNames;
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
using Microsoft.Extensions.Options;

namespace Aethera.Api.Features.Imports;

/// <param name="Readiness">
/// <c>ready</c>: Aethera serves it as soon as it has the ports; <c>prepare</c>: its application is here without this address, preparing adds it;
/// <c>coolify</c>: it stops working when the ports change hands.
/// </param>
/// <param name="WorkloadKind"><c>application</c> or <c>service</c>.</param>
/// <param name="CertificateUntil">When the certificate that is taken over ends; null without one.</param>
public sealed record TakeoverSiteDto(
    string Host, string Path, bool Https, SiteReadiness Readiness, string? Reason, Guid? WorkloadId, string? WorkloadName, string? WorkloadKind, DateTimeOffset? CertificateUntil);

/// <param name="Holder">Which proxy has ports 80 and 443: <c>coolify</c>, <c>aethera</c>, or <c>none</c> when there is no proxy of Coolify on the server.</param>
/// <param name="Blockers">Why the ports cannot be taken over now. Sites that are not ready are not among them.</param>
public sealed record PortTakeoverDto(
    PortHolder Holder, IReadOnlyList<TakeoverSiteDto> Sites, IReadOnlyList<string> Blockers, IReadOnlyList<string> Warnings);

/// <param name="LeaveSites">Go ahead although some sites are not ready: they stop working.</param>
public sealed record TakePortsRequest(bool? LeaveSites = null);

/// <summary>Where Aethera's proxy goes; 18080 and 18443 when left out.</summary>
public sealed record GivePortsBackRequest(int? HttpPort = null, int? HttpsPort = null);

public sealed record PreparedDeploymentDto(Guid WorkloadId, string Name, Guid DeploymentId, Guid JobId);

/// <param name="Domains">The addresses that were added.</param>
/// <param name="Problems">Addresses that could not be added, and why.</param>
public sealed record PrepareTakeoverDto(IReadOnlyList<string> Domains, IReadOnlyList<PreparedDeploymentDto> Deployments, IReadOnlyList<string> Problems);

/// <summary>Taking ports 80 and 443 over from Coolify's proxy, and giving them back (ADR 0021).</summary>
internal static class PortTakeoverEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/servers/{id:guid}/proxy/takeover").WithTags("Imports");
        group.MapGet("/", Get).WithName("getProxyTakeover").Produces<PortTakeoverDto>()
            .WithSummary("Which sites Coolify's proxy serves on this server, and whether Aethera's can serve them instead")
            .RequireRead().ProducesProblem(StatusCodes.Status502BadGateway);
        group.MapPost("/prepare", Prepare).WithName("prepareProxyTakeover").Produces<PrepareTakeoverDto>()
            .WithSummary("Give the applications that moved the addresses they have in Coolify")
            .WithDescription("Adds the missing domains and deploys the version that runs now again, so that Aethera's proxy knows the sites. Visitors still come in through Coolify's proxy and are not interrupted.")
            .RequireRole(AetheraPolicies.Admin).RequireScope(Scopes.Admin).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status502BadGateway);
        group.MapPost("/", TakeOver).WithName("takeProxyPorts").Produces<JobDto>(StatusCodes.Status202Accepted)
            .WithSummary("Take ports 80 and 443 over from Coolify's proxy")
            .WithDescription("A job. A second proxy of Aethera starts with Coolify's certificates and every site is tried on it; then new connections go to it while Coolify's proxy finishes the ones it has and stops; then Aethera's proxy takes the ports. No visitor is refused. A site that does not work through the new proxy stops the takeover before anybody is sent there. Coolify's proxy is stopped, not removed.")
            .RequireRole(AetheraPolicies.Admin).RequireScope(Scopes.Admin).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status502BadGateway);
        group.MapPost("/revert", GiveBack).WithName("revertProxyTakeover").Produces<JobDto>(StatusCodes.Status202Accepted)
            .WithSummary("Give ports 80 and 443 back to Coolify's proxy")
            .WithDescription("A job, the same exchange the other way round. Coolify's proxy passes the visitors of the applications that moved on to Aethera, as before.")
            .RequireRole(AetheraPolicies.Admin).RequireScope(Scopes.Admin).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status502BadGateway);
    }

    private static async Task<PortTakeoverPlan> PlanAsync(
        AetheraDbContext db, ICurrentActor actor, IServerTransportResolver resolver, IOptions<ProxyOptions> options, Guid id, CancellationToken ct)
    {
        await db.GetServerAsync(actor.Org(), id, tracking: false, ct);
        try
        {
            return await PortTakeoverReader.ReadAsync(db, resolver, options.Value, id, ct);
        }
        catch (ServerTransportException ex)
        {
            throw new ApiProblemException(new ApiProblem(StatusCodes.Status502BadGateway, ex.Code, ex.Message));
        }
    }

    private static string Address(TakeoverSite s) => s.Path == "/" ? s.Host : s.Host + s.Path;

    private static async Task<Ok<PortTakeoverDto>> Get(
        Guid id, AetheraDbContext db, ICurrentActor actor, IServerTransportResolver resolver, IOptions<ProxyOptions> options, CancellationToken ct)
    {
        var plan = await PlanAsync(db, actor, resolver, options, id, ct);
        return TypedResults.Ok(new PortTakeoverDto(plan.Holder, plan.Sites.Select(s => new TakeoverSiteDto(
            s.Host, s.Path, s.Https, s.Readiness, s.Reason, s.Workload?.Id, s.Workload?.Name, s.Workload is null ? null : s.Workload is Service ? "service" : "application",
            s.CertificateUntil)).ToList(), plan.Blockers, plan.Warnings));
    }

    private static async Task<Ok<PrepareTakeoverDto>> Prepare(
        Guid id, AetheraDbContext db, ICurrentActor actor, IServerTransportResolver resolver, IOptions<ProxyOptions> options, IAuditLog audit,
        DeploymentService deployments, CancellationToken ct)
    {
        var org = actor.Org();
        var plan = await PlanAsync(db, actor, resolver, options, id, ct);
        if (plan.Holder != PortHolder.Coolify) throw new ApiProblemException(ApiProblems.Conflict("takeover.nothing", "Coolify's proxy does not have the ports of this server."));

        List<string> added = [], problems = [];
        var deploy = new List<Workload>();
        foreach (var group in plan.Sites.Where(s => s.Readiness == SiteReadiness.Prepare).GroupBy(s => s.Workload!.Id))
        {
            var workload = group.First().Workload!;
            var changed = false;
            foreach (var site in group)
            {
                // The domain may be there already, and only not deployed yet.
                if (workload.Domains.Any(d => !d.IsDeleted && d.Hostname == site.Host && d.PathPrefix == site.Path)) { changed = true; continue; }
                try
                {
                    var route = site.Route!;
                    await DomainEndpoints.ValidateOptionsAsync(db, org, workload, site.Host, route.Service, route.RedirectTo, route.StripPath, false, null, ct);
                    await DomainEndpoints.EnsureFreeAsync(db, site.Host, site.Path, null, ct);
                    var domain = new WorkloadDomain
                    {
                        WorkloadId = workload.Id, ServerId = id, PathPrefix = site.Path, HttpsEnabled = site.Https, ComposeService = route.Service, TargetPort = route.Port,
                        StripPathPrefix = route.StripPath, RedirectTo = route.RedirectTo,
                        IsPrimary = route.RedirectTo is null && !workload.Domains.Any(d => d.IsPrimary) && !db.Domains.Local.Any(d => d.WorkloadId == workload.Id && d.IsPrimary),
                    };
                    domain.SetHostname(site.Host);
                    db.Domains.Add(domain);
                    await audit.RecordAsync("domain.created", "domain", domain.Id, new { hostname = site.Host, pathPrefix = site.Path, workloadId = workload.Id, source = "coolify" }, ct);
                    added.Add(Address(site));
                    changed = true;
                }
                catch (ApiProblemException ex)
                {
                    problems.Add($"{Address(site)}: {CoolifyImportEndpoints.Describe(ex.Problem)}");
                }
            }

            if (changed) deploy.Add(workload);
        }

        await db.SaveChangesAsync(ct);
        var queued = new List<PreparedDeploymentDto>();
        foreach (var workload in deploy)
        {
            var deployment = await deployments.DeploySameVersionAsync(workload.Id, ct);
            queued.Add(new(workload.Id, workload.Name, deployment.Deployment.Id, deployment.JobId));
        }

        await audit.RecordAsync("server.proxy_takeover_prepared", "server", id, new { domains = added, deployments = queued.Select(d => d.DeploymentId) }, ct);
        return TypedResults.Ok(new PrepareTakeoverDto(added, queued, problems));
    }

    private static async Task<IResult> TakeOver(
        Guid id, TakePortsRequest? request, AetheraDbContext db, ICurrentActor actor, IServerTransportResolver resolver, IOptions<ProxyOptions> options, IAuditLog audit,
        IJobQueue queue, CancellationToken ct)
    {
        var plan = await PlanAsync(db, actor, resolver, options, id, ct);
        if (plan.Holder == PortHolder.Aethera) throw new ApiProblemException(ApiProblems.Conflict("takeover.already_done", "Aethera's proxy already has ports 80 and 443."));
        if (plan.Holder == PortHolder.None) throw new ApiProblemException(ApiProblems.Conflict("takeover.nothing", "There is no proxy of Coolify on this server."));
        if (plan.Blockers.Count > 0) throw new ApiProblemException(ApiProblems.Conflict("takeover.blocked", string.Join(" ", plan.Blockers)));
        var lost = plan.Sites.Where(s => s.Readiness != SiteReadiness.Ready).ToList();
        if (lost.Count > 0 && request?.LeaveSites != true)
            throw new ApiProblemException(ApiProblems.Conflict("takeover.sites", $"These sites would stop working: {string.Join(", ", lost.Select(Address))}."));
        return await QueueAsync(new PortTakeoverPayload { ServerId = id, LeaveSites = request?.LeaveSites == true }, db, actor, audit, queue, ct);
    }

    private static async Task<IResult> GiveBack(
        Guid id, GivePortsBackRequest? request, AetheraDbContext db, ICurrentActor actor, IServerTransportResolver resolver, IOptions<ProxyOptions> options, IAuditLog audit,
        IJobQueue queue, CancellationToken ct)
    {
        var plan = await PlanAsync(db, actor, resolver, options, id, ct);
        if (plan.Holder != PortHolder.Aethera)
            throw new ApiProblemException(ApiProblems.Conflict("takeover.nothing", "Aethera's proxy does not have ports it took over from Coolify."));
        var (http, https) = (request?.HttpPort ?? 18080, request?.HttpsPort ?? 18443);
        if (http is < 1 or > 65535 or 80 or 443 || https is < 1 or > 65535 or 80 or 443 || http == https)
            throw new ApiProblemException(ApiProblems.InvalidParameter("httpPort", "Two different ports other than 80 and 443 are needed."));
        return await QueueAsync(new PortTakeoverPayload { ServerId = id, GiveBack = true, HttpPort = http, HttpsPort = https }, db, actor, audit, queue, ct);
    }

    private static async Task<IResult> QueueAsync(
        PortTakeoverPayload payload, AetheraDbContext db, ICurrentActor actor, IAuditLog audit, IJobQueue queue, CancellationToken ct)
    {
        var job = await queue.EnqueueAsync(new JobRequest(PortTakeoverJobHandler.JobType, payload)
        {
            OrganizationId = actor.Org(), Resource = new JobResource("server", payload.ServerId), LockKey = PortTakeoverJobHandler.LockKey(payload.ServerId), MaxAttempts = 1,
        }, ct);
        await audit.RecordAsync(payload.GiveBack ? "server.proxy_takeover_revert_requested" : "server.proxy_takeover_requested", "server", payload.ServerId,
            new { jobId = job.Id, payload.LeaveSites, payload.HttpPort, payload.HttpsPort }, ct);
        var dto = await JobMapper.ToDtoWithPositionAsync(db, job, ct);
        return Results.Accepted(dto.Links.Self, dto);
    }
}
