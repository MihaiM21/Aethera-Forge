using Aethera.Api.Features.Resources;
using Aethera.Api.Features.Resources.Secrets;
using Aethera.Api.Http;
using Aethera.Api.Http.Errors;
using Aethera.Api.Security;
using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Engine.Proxy;
using Aethera.Infrastructure.Deployments;
using Aethera.Infrastructure.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Aethera.Api.Features.Deployments;

public sealed record BuildDetectRequest(string RepositoryUrl, string? Branch = null, string? ContextPath = null, Guid? GitCredentialId = null);

public sealed record BuildCandidateDto(
    string Engine, double Confidence, string Reason, string? DockerfilePath, string? InstallCommand, string? BuildCommand, string? StartCommand,
    string? OutputDirectory, string Language, IReadOnlyList<int> SuggestedPorts);

public sealed record BuildDetectResponse(IReadOnlyList<BuildCandidateDto> Candidates, string CommitSha);

public sealed record ProxyStatusDto(string Provider, string Version, bool Running, bool Changed);

/// <summary>The host ports of a server's proxy (ADR 0017); 80 and 443 unless another proxy holds those.</summary>
public sealed record SetProxyPortsRequest
{
    public int? HttpPort { get; init; }
    public int? HttpsPort { get; init; }
}

/// <param name="HttpChallengeWorks">Let's Encrypt HTTP-01 certificates can be issued: the proxy is on port 80.</param>
public sealed record ProxyPortsDto(int HttpPort, int HttpsPort, bool HttpChallengeWorks);

public sealed class SetProxyPortsValidator : AbstractValidator<SetProxyPortsRequest>
{
    public SetProxyPortsValidator()
    {
        RuleFor(x => x.HttpPort).NotNull().InclusiveBetween(1, 65535);
        RuleFor(x => x.HttpsPort).NotNull().InclusiveBetween(1, 65535);
        RuleFor(x => x.HttpsPort).NotEqual(x => x.HttpPort).WithErrorCode("not_unique").WithMessage("Must differ from the HTTP port.")
            .When(x => x.HttpPort is not null && x.HttpsPort is not null);
    }
}

internal static class BuildEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var servers = api.MapGroup("/servers/{id:guid}").WithTags("Builds");
        servers.MapPost("/build-detect", Detect).WithName("detectBuildMethod").RequireWrite()
            .Produces<BuildDetectResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status502BadGateway);
        servers.MapPost("/proxy/ensure", EnsureProxy).WithName("ensureServerProxy").RequireAdmin(Scopes.ServersWrite).Produces<ProxyStatusDto>();
        servers.MapPut("/proxy/ports", SetProxyPorts).WithName("setServerProxyPorts")
            .WithSummary("Move the server's proxy to other host ports")
            .WithDescription("Applied on the server first and saved only when it worked: a port that something else holds is refused (`proxy.ports_failed`) and the proxy stays where it was. Ports other than 80 and 443 let it run next to another proxy; Let's Encrypt HTTP-01 certificates need port 80.")
            .Validate<SetProxyPortsRequest>()
            .RequireAdmin(Scopes.ServersWrite).Produces<ProxyPortsDto>().ProducesProblem(StatusCodes.Status502BadGateway);
    }

    private static async Task<Ok<BuildDetectResponse>> Detect(
        Guid id, BuildDetectRequest request, AetheraDbContext db, ICurrentActor actor, SecretVault vault, IServerTransportResolver resolver, CancellationToken ct)
    {
        var org = actor.Org();
        await db.GetServerAsync(org, id, tracking: false, ct);
        if (string.IsNullOrWhiteSpace(request.RepositoryUrl) || request.RepositoryUrl.StartsWith('-') || request.RepositoryUrl.Length > 2000)
            throw new ApiProblemException(ApiProblems.InvalidParameter("repositoryUrl", "A repository URL is required."));

        GitCredentialSpec? credential = null;
        if (request.GitCredentialId is { } cid)
        {
            var c = await db.GitCredentials.AsNoTracking().Include(x => x.Secret).FirstOrDefaultAsync(x => x.Id == cid && x.OrganizationId == org, ct)
                    ?? throw new ApiProblemException(ApiProblems.NotFound("git_credential", cid));
            if (GitCredentialHost.Refusal(c.Host, c.Kind, request.RepositoryUrl) is { } refusal)
                throw new ApiProblemException(ApiProblems.Validation([FieldError.AtPointer("/gitCredentialId", "git_credential.host_mismatch", refusal)]));
            var (_, value) = await vault.RevealAsync(c.Secret, null, ct);
            credential = GitCredentialSpec.For(c, value);
        }

        var command = new BuildDetectCommand(new GitSourceSpec(request.RepositoryUrl, request.Branch, Depth: 1, Credentials: credential), request.ContextPath);
        ResolvedOutcome<BuildDetection> resolved;
        try
        {
            resolved = await resolver.ExecuteAsync<BuildDetectCommand, BuildDetection>(
                id, command, CommandOptions.For($"detect:{Guid.NewGuid():N}"), ct);
        }
        catch (ServerTransportException ex)
        {
            throw new ApiProblemException(new ApiProblem(StatusCodes.Status502BadGateway, ex.Code, ex.Message));
        }
        if (!resolved.Outcome.Succeeded)
            throw new ApiProblemException(new ApiProblem(StatusCodes.Status502BadGateway, "build.detect_failed", resolved.Outcome.ErrorMessage ?? "The repository could not be inspected."));

        var result = resolved.Outcome.EnsureSucceeded();
        return TypedResults.Ok(new BuildDetectResponse(
            result.Candidates.Select(c => new BuildCandidateDto(
                c.EngineName is { Length: > 0 } ? c.EngineName : c.Engine.ToString().ToLowerInvariant(), c.Confidence, c.Reason, Blank(c.DockerfilePath),
                Blank(c.InstallCommand), Blank(c.BuildCommand), Blank(c.StartCommand), Blank(c.OutputDir), c.Language, c.SuggestedPorts)).ToList(),
            result.CommitSha));
    }

    private static async Task<Ok<ProxyPortsDto>> SetProxyPorts(
        Guid id, SetProxyPortsRequest request, AetheraDbContext db, ICurrentActor actor, IAuditLog audit, IProxyProvider proxy,
        IOptions<ProxyOptions> options, IServerTransportResolver resolver, ISecretProtector protector, CancellationToken ct)
    {
        var server = await db.GetServerAsync(actor.Org(), id, tracking: false, ct);
        var (http, https) = (request.HttpPort!.Value, request.HttpsPort!.Value);
        var previous = (Http: server.ProxyHttpPort ?? 80, Https: server.ProxyHttpsPort ?? 443);
        var command = await ProxyConfigurator.BuildEnsureCommandAsync(db, protector, proxy, options.Value, id, onSecret: null, ct, (http, https));
        ResolvedOutcome<ProxyEnsured> resolved;
        // Not the request's token: a UI opened through this very proxy loses its connection when the proxy moves. Giving up then would leave
        // the old ports stored, and the next deployment would move the proxy back.
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            resolved = await resolver.ExecuteAsync<ProxyEnsureCommand, ProxyEnsured>(id, command, CommandOptions.For($"proxy:ports:{Guid.NewGuid():N}"), timeout.Token);
        }
        catch (ServerTransportException ex)
        {
            throw new ApiProblemException(new ApiProblem(StatusCodes.Status502BadGateway, ex.Code, ex.Message));
        }
        if (!resolved.Outcome.Succeeded)
            throw new ApiProblemException(new ApiProblem(StatusCodes.Status502BadGateway, "proxy.ports_failed", resolved.Outcome.ErrorMessage ?? "The proxy could not be moved."));

        // The proxy moved: the row must follow. Written directly, because the agent's heartbeats
        // changed the row (and its version) while the proxy was being moved.
        int? storedHttp = http == 80 ? null : http, storedHttps = https == 443 ? null : https;
        await db.Servers.Where(s => s.Id == id).ExecuteUpdateAsync(
            u => u.SetProperty(s => s.ProxyHttpPort, storedHttp).SetProperty(s => s.ProxyHttpsPort, storedHttps), CancellationToken.None);
        await audit.RecordAsync("server.proxy_ports_changed", "server", id,
            new { from = $"{previous.Http}/{previous.Https}", to = $"{http}/{https}" }, CancellationToken.None);
        return TypedResults.Ok(new ProxyPortsDto(http, https, HttpChallengeWorks: http == 80));
    }

    private static async Task<Ok<ProxyStatusDto>> EnsureProxy(
        Guid id, AetheraDbContext db, ICurrentActor actor, IAuditLog audit, IProxyProvider proxy, IOptions<ProxyOptions> options,
        IServerTransportResolver resolver, ISecretProtector protector, CancellationToken ct)
    {
        await db.GetServerAsync(actor.Org(), id, tracking: false, ct);
        var o = options.Value;
        var command = await ProxyConfigurator.BuildEnsureCommandAsync(db, protector, proxy, o, id, onSecret: null, ct);
        ResolvedOutcome<ProxyEnsured> resolved;
        try
        {
            resolved = await resolver.ExecuteAsync<ProxyEnsureCommand, ProxyEnsured>(id, command, CommandOptions.For($"proxy:{Guid.NewGuid():N}"), ct);
        }
        catch (ServerTransportException ex)
        {
            throw new ApiProblemException(new ApiProblem(StatusCodes.Status502BadGateway, ex.Code, ex.Message));
        }
        if (!resolved.Outcome.Succeeded)
            throw new ApiProblemException(new ApiProblem(StatusCodes.Status502BadGateway, "proxy.ensure_failed", resolved.Outcome.ErrorMessage ?? "The proxy could not be started."));
        var result = resolved.Outcome.EnsureSucceeded();
        await audit.RecordAsync("server.proxy_ensured", "server", id, new { result.Provider, result.Version, result.Changed }, ct);
        return TypedResults.Ok(new ProxyStatusDto(result.Provider, result.Version, result.Running, result.Changed));
    }

    private static string? Blank(string? s) => string.IsNullOrEmpty(s) ? null : s;
}
