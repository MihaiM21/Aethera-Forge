using System.Text;
using System.Text.Json;
using Aethera.Api.Features.Resources;
using Aethera.Api.Features.Resources.Secrets;
using Aethera.Api.Http;
using Aethera.Api.Http.Errors;
using Aethera.Api.Security;
using Aethera.Domain;
using Aethera.Engine.Git;
using Aethera.Infrastructure.Deployments;
using Aethera.Infrastructure.GitHub;
using Aethera.Infrastructure.Notifications;
using Aethera.Infrastructure.Persistence;
using Aethera.Infrastructure.Previews;
using FluentValidation;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Aethera.Api.Features.Deployments;

public sealed record GitHubManifestRequest
{
    /// <summary>The app's name on GitHub (unique there). Default: <c>aethera-</c> and a few random characters.</summary>
    public string? Name { get; init; }

    /// <summary>Create the app under this GitHub organization instead of the person's own account.</summary>
    public string? Organization { get; init; }
}

/// <summary>Post <see cref="Manifest"/> as the form field <c>manifest</c> to <see cref="Url"/>; GitHub comes back with <c>code</c> and <c>state</c>.</summary>
public sealed record GitHubManifestResponse(string Url, string Manifest, string State);

public sealed record CompleteGitHubAppRequest
{
    public string? Code { get; init; }
    public string? State { get; init; }
}

public sealed record GitHubRepositoryResponse(string FullName, string CloneUrl, string DefaultBranch, bool Private);

public sealed record GitHubRepositoriesResponse(IReadOnlyList<GitHubRepositoryResponse> Items);

public sealed class GitHubManifestValidator : AbstractValidator<GitHubManifestRequest>
{
    public GitHubManifestValidator()
    {
        // GitHub limits app names to 34 characters.
        RuleFor(x => x.Name).MaximumLength(34);
        RuleFor(x => x.Organization).Matches("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})$").WithErrorCode("pattern").When(x => !string.IsNullOrEmpty(x.Organization));
    }
}

public sealed class CompleteGitHubAppValidator : AbstractValidator<CompleteGitHubAppRequest>
{
    public CompleteGitHubAppValidator()
    {
        RuleFor(x => x.Code).NotEmpty().MaximumLength(200);
        RuleFor(x => x.State).NotEmpty().MaximumLength(2000);
    }
}

/// <summary>
/// GitHub App integration (ADR 0015): create the app from a manifest, learn where it is installed, list its repositories, and receive its
/// webhooks. The app's private key and webhook secret are managed secrets and never leave the control plane.
/// </summary>
internal static class GitHubAppEndpoints
{
    private static readonly TimeSpan StateLifetime = TimeSpan.FromHours(1);
    private const string StatePurpose = "github-app-manifest";

    private sealed record ManifestState(Guid Organization, Guid Credential, Guid? User, DateTimeOffset Expires);

    public static void Map(IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/git-credentials").WithTags("Git credentials");
        group.MapPost("/github-app/manifest", Manifest).WithName("startGitHubApp").Validate<GitHubManifestRequest>()
            .RequireAdmin().RequireScope(Scopes.SecretsWrite);
        group.MapPost("/github-app", Complete).WithName("completeGitHubApp").Validate<CompleteGitHubAppRequest>()
            .RequireAdmin().RequireScope(Scopes.SecretsWrite);
        group.MapPost("/{id:guid}/github-app/installation", Installation).WithName("refreshGitHubAppInstallation").RequireAdmin();
        // The names of private repositories: for those who configure applications, not for viewers.
        group.MapGet("/{id:guid}/repositories", Repositories).WithName("listGitHubAppRepositories").RequireWrite();
    }

    /// <summary>The app's own webhook. Anonymous by design: every delivery is authenticated by its signature.</summary>
    public static void MapReceiver(IEndpointRouteBuilder app) =>
        app.MapPost("/webhooks/github-app/{credentialId:guid}", Receive).WithName("receiveGitHubAppWebhook").WithTags("Webhooks").AllowAnonymous()
            .AddEndpointFilter<WebhookRateLimitFilter>().ExcludeFromDescription().DisableAntiforgery();

    private static async Task<Ok<GitHubManifestResponse>> Manifest(
        GitHubManifestRequest request, AetheraDbContext db, ICurrentActor actor, ISecretProtector protector, IClock clock,
        IOptions<NotificationOptions> options, CancellationToken ct)
    {
        var publicUrl = await ProxySettingsStore.PublicUrlAsync(db, options.Value.PublicUrl, ct)
                        ?? throw new ApiProblemException(ApiProblems.Conflict("github_app.no_public_url",
                            "GitHub has to reach this instance: set its domain first (Settings > Proxy)."));
        publicUrl = publicUrl.TrimEnd('/');
        var credentialId = Guid.CreateVersion7();
        var manifest = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["name"] = string.IsNullOrWhiteSpace(request.Name) ? "aethera-" + SecretVault.GeneratePassword(8).ToLowerInvariant() : request.Name.Trim(),
            ["url"] = publicUrl,
            ["hook_attributes"] = new { url = $"{publicUrl}/webhooks/github-app/{credentialId}", active = true },
            ["redirect_url"] = $"{publicUrl}/settings",
            ["setup_url"] = $"{publicUrl}/settings",
            ["public"] = false,
            ["default_permissions"] = new Dictionary<string, string> { ["contents"] = "read", ["metadata"] = "read", ["pull_requests"] = "write" },
            ["default_events"] = new[] { "push", "pull_request" },
        });
        var state = Protect(protector, new ManifestState(actor.Org(), credentialId, actor.UserId, clock.UtcNow + StateLifetime));
        var owner = string.IsNullOrEmpty(request.Organization) ? "" : $"/organizations/{request.Organization}";
        return TypedResults.Ok(new GitHubManifestResponse($"https://github.com{owner}/settings/apps/new?state={state}", manifest, state));
    }

    private static async Task<Created<GitCredentialResponse>> Complete(
        CompleteGitHubAppRequest request, AetheraDbContext db, ICurrentActor actor, IAuditLog audit, SecretVault vault, ISecretProtector protector,
        IClock clock, GitHubAppClient github, CancellationToken ct)
    {
        var org = actor.Org();
        // The state proves this organization started the flow: nobody can make an administrator adopt an app that someone else created.
        if (Unprotect(protector, request.State!) is not { } state || state.Organization != org || state.User != actor.UserId || state.Expires < clock.UtcNow)
            throw new ApiProblemException(ApiProblems.Validation([FieldError.AtPointer("/state", "invalid",
                "This link has expired or was started by someone else. Start again.")]));
        if (await db.GitCredentials.IgnoreQueryFilters().AnyAsync(c => c.Id == state.Credential, ct))
            throw new ApiProblemException(ApiProblems.AlreadyExists("git_credential", "This GitHub App is already connected."));

        var app = await Call(() => github.ConvertManifestAsync(request.Code!, ct));
        var name = $"GitHub App {app.Slug}";
        var credential = new GitCredential
        {
            OrganizationId = org, Name = name, Kind = GitCredentialKind.GitHubApp, Provider = GitProvider.GitHub, Username = "x-access-token",
            Host = "github.com", GitHubAppId = app.Id, GitHubAppSlug = app.Slug,
        };
        typeof(Entity).GetProperty(nameof(Entity.Id))!.SetValue(credential, state.Credential);
        var key = vault.Create(org, $"github-app/{credential.Id.ToString("N")[^12..]}/key", $"Private key of '{name}'.", app.PrivateKey,
            purpose: SecretPurpose.GitCredential);
        var hook = vault.Create(org, $"github-app/{credential.Id.ToString("N")[^12..]}/webhook", $"Webhook secret of '{name}'.", app.WebhookSecret,
            purpose: SecretPurpose.WebhookSecret);
        (credential.SecretId, credential.Secret, credential.WebhookSecretId, credential.WebhookSecret) = (key.Id, key, hook.Id, hook);
        db.GitCredentials.Add(credential);
        await audit.RecordAsync("git_credential.created", "git_credential", credential.Id, new { name, kind = "gitHubApp", appId = app.Id }, ct);
        return TypedResults.Created(ResourceHttp.Path("git-credentials", credential.Id), GitCredentialEndpoints.ToResponse(credential));
    }

    private static async Task<Ok<GitCredentialResponse>> Installation(
        Guid id, AetheraDbContext db, ICurrentActor actor, IAuditLog audit, SecretVault vault, GitHubAppClient github, CancellationToken ct)
    {
        var credential = await FindAsync(db, actor.Org(), id, ct);
        var (_, key) = await vault.RevealAsync(credential.Secret, null, ct);
        var installation = (await Call(() => github.ListInstallationsAsync(credential.GitHubAppId!.Value, key, ct))).FirstOrDefault();
        if (installation?.Id != credential.GitHubInstallationId)
        {
            (credential.GitHubInstallationId, credential.GitHubAccount) = (installation?.Id, installation?.Account);
            await audit.RecordAsync("git_credential.installation_changed", "git_credential", id, new { account = installation?.Account }, ct);
        }

        return TypedResults.Ok(GitCredentialEndpoints.ToResponse(credential));
    }

    private static async Task<Ok<GitHubRepositoriesResponse>> Repositories(
        Guid id, AetheraDbContext db, ICurrentActor actor, SecretVault vault, GitHubAppClient github, CancellationToken ct)
    {
        var credential = await FindAsync(db, actor.Org(), id, ct);
        if (credential.GitHubInstallationId is not { } installation)
            throw new ApiProblemException(ApiProblems.Conflict("github_app.not_installed", "Install the app on your GitHub account first."));
        var (_, key) = await vault.RevealAsync(credential.Secret, null, ct);
        var repositories = await Call(async () =>
        {
            var token = await github.CreateTokenAsync(credential.GitHubAppId!.Value, key, installation, null,
                new Dictionary<string, string> { ["metadata"] = "read" }, ct);
            return await github.ListRepositoriesAsync(token, ct);
        });
        return TypedResults.Ok(new GitHubRepositoriesResponse(repositories
            .OrderBy(r => r.FullName, StringComparer.OrdinalIgnoreCase)
            .Select(r => new GitHubRepositoryResponse(r.FullName, r.CloneUrl, r.DefaultBranch, r.Private)).ToList()));
    }

    // ---- receiver -------------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> Receive(
        Guid credentialId, HttpRequest request, AetheraDbContext db, SecretVault vault, DeploymentService deployments, PreviewService previews,
        IClock clock, ILoggerFactory loggers, CancellationToken ct)
    {
        var log = loggers.CreateLogger("Aethera.Webhooks");
        if (await WebhookEndpoints.ReadBodyAsync(request, ct) is not { } body) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        var credential = await db.GitCredentials.Include(c => c.WebhookSecret)
            .FirstOrDefaultAsync(c => c.Id == credentialId && c.Kind == GitCredentialKind.GitHubApp, ct);
        if (credential?.WebhookSecret is null) return Results.Unauthorized();

        var headers = request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var provider = GitProviders.For(GitProvider.GitHub);
        var (_, secret) = await vault.RevealAsync(credential.WebhookSecret, null, ct);
        if (!provider.VerifySignature(headers, body, secret))
        {
            log.LogWarning("GitHub App webhook {CredentialId}: signature verification failed.", credentialId);
            return Results.Unauthorized();
        }

        JsonElement payload;
        try
        {
            using var document = JsonDocument.Parse(body);
            payload = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Results.BadRequest(new WebhookResultDto(WebhookOutcome.Rejected, "The payload was not understood.", null));
        }

        if (headers.GetValueOrDefault("X-GitHub-Event") == "installation")
        {
            ApplyInstallation(credential, payload);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new WebhookResultDto(WebhookOutcome.Accepted, "The installation was recorded.", null));
        }

        var evt = provider.Parse(headers, body);
        if (evt is null) return Results.BadRequest(new WebhookResultDto(WebhookOutcome.Rejected, "The payload was not understood.", null));
        if (!evt.IsPush && evt.PullRequest is null) return Results.Ok(new WebhookResultDto(WebhookOutcome.Ignored, "This event does not deploy.", null));

        var repository = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("repository", out var r) && r.TryGetProperty("full_name", out var n)
            ? n.GetString()
            : null;
        if (repository is null) return Results.BadRequest(new WebhookResultDto(WebhookOutcome.Rejected, "The payload names no repository.", null));

        // Only applications that use this very app: a delivery can never reach another organization's.
        var candidates = await db.Applications.AsNoTracking()
            .Where(a => a.GitSource!.GitCredentialId == credential.Id)
            .Select(a => new { a.Id, a.GitSource!.RepositoryUrl }).ToListAsync(ct);
        var targets = candidates
            .Where(c => string.Equals(RepositoryAddress.Parse(c.RepositoryUrl)?.Path, repository, StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Id).ToList();

        var results = new List<WebhookResultDto>();
        foreach (var applicationId in targets)
        {
            try
            {
                var endpoint = await EndpointAsync(db, vault, credential.OrganizationId, applicationId, ct);
                if (endpoint.Enabled)
                    results.Add(await WebhookEndpoints.ProcessAsync(endpoint, evt, body, db, deployments, previews, clock, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One application that cannot be deployed must not keep the others from being deployed.
                log.LogWarning(ex, "GitHub App webhook {CredentialId}: application {ApplicationId} failed.", credentialId, applicationId);
                db.ChangeTracker.Clear();
                results.Add(new WebhookResultDto(WebhookOutcome.Rejected, "The application could not be deployed; see the server log.", null));
            }
        }

        var accepted = results.FirstOrDefault(x => x.Outcome == WebhookOutcome.Accepted);
        if (accepted is not null) return Results.Accepted(null, accepted);
        return Results.Ok(results.FirstOrDefault() ?? new WebhookResultDto(WebhookOutcome.Ignored, "No application deploys this repository with this app.", null));
    }

    /// <summary>
    /// The application's webhook row, which carries its delivery history, branch filter and on/off switch. Created on the first delivery, with a
    /// random secret that nobody knows: setting up a repository webhook by hand rotates it.
    /// </summary>
    private static async Task<WebhookEndpoint> EndpointAsync(AetheraDbContext db, SecretVault vault, Guid org, Guid applicationId, CancellationToken ct)
    {
        var endpoint = await db.WebhookEndpoints.FirstOrDefaultAsync(e => e.WorkloadId == applicationId, ct);
        if (endpoint is not null) return endpoint;
        var slug = await db.Applications.Where(a => a.Id == applicationId).Select(a => a.Slug).FirstAsync(ct);
        var secret = vault.Create(org, $"webhook:{slug}", "Git webhook secret", SecretVault.GeneratePassword(40), workloadId: applicationId,
            purpose: SecretPurpose.WebhookSecret);
        endpoint = new WebhookEndpoint { WorkloadId = applicationId, Provider = GitProvider.GitHub, SecretId = secret.Id };
        db.WebhookEndpoints.Add(endpoint);
        await db.SaveChangesAsync(ct);
        return endpoint;
    }

    private static void ApplyInstallation(GitCredential credential, JsonElement payload)
    {
        if (!payload.TryGetProperty("installation", out var installation) || !installation.TryGetProperty("id", out var id)) return;
        switch (payload.TryGetProperty("action", out var action) ? action.GetString() : null)
        {
            case "created" or "unsuspend" or "new_permissions_accepted":
                credential.GitHubInstallationId = id.GetInt64();
                credential.GitHubAccount = installation.TryGetProperty("account", out var account) && account.TryGetProperty("login", out var login)
                    ? login.GetString()
                    : null;
                break;
            case "deleted" or "suspend" when credential.GitHubInstallationId == id.GetInt64():
                (credential.GitHubInstallationId, credential.GitHubAccount) = (null, null);
                break;
        }
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------------------

    private static async Task<GitCredential> FindAsync(AetheraDbContext db, Guid org, Guid id, CancellationToken ct) =>
        await db.GitCredentials.Include(c => c.Secret)
            .FirstOrDefaultAsync(c => c.Id == id && c.OrganizationId == org && c.Kind == GitCredentialKind.GitHubApp, ct)
        ?? throw new ApiProblemException(ApiProblems.NotFound("git_credential", id));

    private static async Task<T> Call<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (GitHubApiException ex)
        {
            throw new ApiProblemException(new ApiProblem(StatusCodes.Status502BadGateway, "github_app.github_failed", ex.Message));
        }
    }

    private static string Protect(ISecretProtector protector, ManifestState state)
    {
        var value = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(state), StatePurpose);
        return WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(value));
    }

    private static ManifestState? Unprotect(ISecretProtector protector, string state)
    {
        try
        {
            var value = JsonSerializer.Deserialize<ProtectedValue>(WebEncoders.Base64UrlDecode(state));
            return value is null ? null : JsonSerializer.Deserialize<ManifestState>(protector.Unprotect(value, StatePurpose));
        }
        catch (Exception ex) when (ex is FormatException or JsonException or System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            return null;
        }
    }
}
