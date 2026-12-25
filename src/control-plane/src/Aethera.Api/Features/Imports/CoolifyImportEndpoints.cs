using System.Text.Json.Nodes;
using Aethera.Api.Features.Placement;
using Aethera.Api.Features.Resources;
using Aethera.Api.Features.Resources.DomainNames;
using Aethera.Api.Features.Resources.Secrets;
using Aethera.Api.Features.Resources.Trust;
using Aethera.Api.Features.Resources.Workloads;
using Aethera.Api.Http;
using Aethera.Api.Http.Errors;
using Aethera.Api.Security;
using Aethera.Domain;
using Aethera.Infrastructure.Placement;
using Aethera.Infrastructure.Deployments;
using Aethera.Infrastructure.Imports;
using Aethera.Infrastructure.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Aethera.Api.Features.Imports;

public record CoolifyConnectionRequest
{
    /// <summary>The address of the Coolify panel, for example <c>http://10.0.0.5:8000</c>.</summary>
    public string? Url { get; init; }

    /// <summary>A Coolify API token with <c>read</c> and <c>read:sensitive</c>. Used for this request only: never stored or logged.</summary>
    public string? Token { get; init; }
}

public sealed record CoolifyImportRequest : CoolifyConnectionRequest
{
    public Guid? ServerId { get; init; }

    /// <summary>The <c>sourceId</c> of the applications to create, from the preview.</summary>
    public List<string>? ApplicationIds { get; init; }

    /// <summary>Used by the applications whose repository is on the credential's host (for example a connected GitHub App).</summary>
    public Guid? GitCredentialId { get; init; }

    /// <summary>Also add the domains Coolify serves. Their certificates need DNS to point at the new server, so this is off by default.</summary>
    public bool? IncludeDomains { get; init; }
}

public sealed record CoolifyApplicationDto(
    string SourceId, string Name, string Project, string Environment, string SourceKind, string? Repository, string? Branch, string? Image,
    IReadOnlyList<string> Domains, int Variables, int Secrets, IReadOnlyList<string> HiddenVariables, IReadOnlyList<string> Warnings, string? Unsupported);

/// <summary>A Coolify service or database: listed so nothing is forgotten, recreated by hand from a template.</summary>
public sealed record CoolifyOtherDto(string Name, string Type, string Project, string Environment);

/// <param name="Truncated">Coolify holds more applications than one preview lists.</param>
public sealed record CoolifyPreviewDto(
    IReadOnlyList<CoolifyApplicationDto> Applications, IReadOnlyList<CoolifyOtherDto> Services, IReadOnlyList<CoolifyOtherDto> Databases, bool Truncated);

public sealed record CoolifyImportResultDto(string SourceId, string Name, string Status, Guid? ApplicationId, string? Message, IReadOnlyList<string> Warnings);

public sealed record CoolifyImportDto(IReadOnlyList<CoolifyImportResultDto> Results);

public sealed class CoolifyConnectionValidator : AbstractValidator<CoolifyConnectionRequest>
{
    public CoolifyConnectionValidator()
    {
        RuleFor(x => x.Url).NotEmpty().MaximumLength(500).Must(u => u is null || CoolifyClient.ApiBaseOf(u) is not null)
            .WithErrorCode("pattern").WithMessage("Must be the http(s) address of the Coolify panel.");
        RuleFor(x => x.Token).NotEmpty().MaximumLength(500).Must(t => t is null || !t.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            .WithErrorCode("pattern").WithMessage("Must be a Coolify API token.");
    }
}

public sealed class CoolifyImportValidator : AbstractValidator<CoolifyImportRequest>
{
    public CoolifyImportValidator()
    {
        Include(new CoolifyConnectionValidator());
        RuleFor(x => x.ServerId).NotNull();
        RuleFor(x => x.ApplicationIds).NotEmpty().Must(ids => ids is null || ids.Count <= CoolifyImportEndpoints.MaxApplications)
            .WithErrorCode("range").WithMessage($"At most {CoolifyImportEndpoints.MaxApplications} applications at a time.");
    }
}

/// <summary>
/// Import from Coolify: a preview that reads and changes nothing (and returns no variable values), then creation of the chosen
/// applications with their variables, deploy commands and watch paths. Nothing is deployed and automatic deploys stay off, so Coolify
/// keeps serving until the administrator moves over. Administrators only.
/// </summary>
internal static class CoolifyImportEndpoints
{
    public const int MaxApplications = 100;
    private const int MaxProjects = 100;

    public static void Map(IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/imports/coolify").WithTags("Imports");
        group.MapPost("/preview", Preview).WithName("previewCoolifyImport").Produces<CoolifyPreviewDto>().Validate<CoolifyConnectionRequest>()
            .WithSummary("List what a Coolify installation holds and how it would be imported (changes nothing, returns no variable values)")
            .RequireRole(AetheraPolicies.Admin).RequireScope(Scopes.Admin);
        group.MapPost("/", Import).WithName("importFromCoolify").Produces<CoolifyImportDto>().Validate<CoolifyImportRequest>()
            .WithSummary("Create the chosen Coolify applications (nothing is deployed)")
            .RequireRole(AetheraPolicies.Admin).RequireScope(Scopes.Admin);
    }

    private sealed record Source(string ProjectName, string EnvironmentName);

    private static async Task<IResult> Preview(CoolifyConnectionRequest request, ICoolifyApi coolify, CancellationToken ct)
    {
        var source = new CoolifySource(CoolifyClient.ApiBaseOf(request.Url)!, request.Token!);
        try
        {
            var environments = await EnvironmentsAsync(coolify, source, ct);
            var applications = new List<CoolifyApplicationDto>();
            var all = (await coolify.ListAsync(source, "applications", ct)).OfType<JsonObject>().ToList();
            foreach (var application in all.Take(MaxApplications))
            {
                if (Uuid(application) is not { } uuid) continue;
                var mapped = CoolifyMapper.Map(application, await coolify.ListAsync(source, $"applications/{uuid}/envs", ct));
                var (project, environment) = Where(environments, application);
                applications.Add(new(
                    uuid, mapped.Request.Name!, project, environment, mapped.Request.SourceKind!, mapped.Request.GitSource?.RepositoryUrl,
                    mapped.Request.GitSource?.Branch, mapped.Request.Image?.Image,
                    mapped.Domains.Select(d => (d.Https ? "https://" : "http://") + d.Hostname + (d.PathPrefix == "/" ? "" : d.PathPrefix)).ToList(),
                    mapped.Variables.Count, mapped.Variables.Count(v => v.IsSecret), mapped.HiddenVariables, mapped.Warnings, mapped.Unsupported));
            }

            return TypedResults.Ok(new CoolifyPreviewDto(applications,
                await OthersAsync(coolify, source, "services", "service_type", environments, ct),
                await OthersAsync(coolify, source, "databases", "database_type", environments, ct), all.Count > MaxApplications));
        }
        catch (CoolifyException ex)
        {
            return ApiProblems.Validation([FieldError.AtPointer("/url", "coolify.unreachable", ex.Message)]);
        }
    }

    private static async Task<IResult> Import(
        CoolifyImportRequest request, ICoolifyApi coolify, AetheraDbContext db, ICurrentActor actor, IAuditLog audit, SecretVault vault,
        TrustPolicy trust, IOptions<ProxyOptions> proxy, IPlacementService placement, ServerCapacityReader capacities,
        IValidator<CreateApplicationRequest> validator, CancellationToken ct)
    {
        ManagedSecrets.RequireTokenScope(actor);
        var org = actor.Org();
        var references = new ReferenceCheck();
        var server = references.Check(await db.FindServerAsync(org, request.ServerId, ct), "/serverId", "server");
        var credential = request.GitCredentialId is { } credentialId
            ? references.Check(await db.GitCredentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == credentialId && c.OrganizationId == org, ct),
                "/gitCredentialId", "git credential")
            : null;
        references.ThrowIfAny();

        var source = new CoolifySource(CoolifyClient.ApiBaseOf(request.Url)!, request.Token!);
        Dictionary<long, Source> environments;
        List<JsonObject> applications;
        try
        {
            environments = await EnvironmentsAsync(coolify, source, ct);
            var wanted = request.ApplicationIds!.ToHashSet(StringComparer.Ordinal);
            applications = (await coolify.ListAsync(source, "applications", ct)).OfType<JsonObject>()
                .Where(a => Uuid(a) is { } uuid && wanted.Contains(uuid)).ToList();
        }
        catch (CoolifyException ex)
        {
            return ApiProblems.Validation([FieldError.AtPointer("/url", "coolify.unreachable", ex.Message)]);
        }

        var results = new List<CoolifyImportResultDto>();
        foreach (var application in applications)
        {
            var uuid = Uuid(application)!;
            var name = CoolifyMapper.Text(application, "name") ?? uuid;
            try
            {
                var mapped = CoolifyMapper.Map(application, await coolify.ListAsync(source, $"applications/{uuid}/envs", ct));
                if (mapped.Unsupported is { } why)
                {
                    results.Add(new(uuid, name, "skipped", null, why, mapped.Warnings));
                    continue;
                }

                var warnings = mapped.Warnings.ToList();
                var (projectName, environmentName) = Where(environments, application);
                var environment = await EnsureEnvironmentAsync(db, org, audit, projectName, environmentName, ct);
                var slug = Slug.FromName(name);
                if (await db.Workloads.AnyAsync(w => w.EnvironmentId == environment.Id && w.Slug == slug, ct))
                {
                    results.Add(new(uuid, name, "skipped", null, $"'{slug}' already exists in {projectName} / {environmentName}.", warnings));
                    continue;
                }

                var domains = request.IncludeDomains == true ? mapped.Domains : [];
                var create = mapped.Request with { EnvironmentId = environment.Id, ServerId = server!.Id, AutoDomain = domains.Count == 0 };
                if (credential is not null && create.GitSource is { RepositoryUrl: { } url } git)
                {
                    if (GitCredentialHost.Refusal(credential.Host, credential.Kind, url) is null) create = create with { GitSource = git with { GitCredentialId = credential.Id } };
                    else warnings.Add($"The git credential '{credential.Name}' is for another host and was not selected.");
                }

                var validation = await validator.ValidateAsync(create, ct);
                if (!validation.IsValid)
                {
                    results.Add(new(uuid, name, "failed", null, string.Join(" ", validation.Errors.Select(e => $"{e.PropertyName}: {e.ErrorMessage}")), warnings));
                    continue;
                }

                var (app, placementWarnings, details) = await ApplicationEndpoints.AddAsync(create, db, actor, trust, proxy.Value, placement, capacities, ct);
                warnings.AddRange(placementWarnings);
                AddVariables(db, vault, org, app, mapped.Variables);
                await AddDomainsAsync(db, org, app, domains, warnings, ct);
                await audit.RecordAsync("application.created", "application", app.Id, details, ct); // saves the application with all of it
                results.Add(new(uuid, name, "created", app.Id,
                    mapped.HiddenVariables.Count == 0 ? null : $"Coolify does not give out these values, set them by hand: {string.Join(", ", mapped.HiddenVariables)}.",
                    warnings));
            }
            catch (ApiProblemException ex)
            {
                results.Add(new(uuid, name, "failed", null, Describe(ex.Problem), []));
            }
            catch (CoolifyException ex)
            {
                results.Add(new(uuid, name, "failed", null, ex.Message, []));
            }
            catch (DbUpdateException)
            {
                results.Add(new(uuid, name, "failed", null, "It could not be saved: a name or a domain is probably already taken.", []));
            }
            finally
            {
                db.ChangeTracker.Clear(); // what a failed application added must not be saved with the next one
            }
        }

        await audit.RecordAsync("import.coolify", "", null, new
        {
            host = source.ApiBase.Host, created = results.Count(r => r.Status == "created"), skipped = results.Count(r => r.Status == "skipped"),
            failed = results.Count(r => r.Status == "failed"),
        }, ct);
        return TypedResults.Ok(new CoolifyImportDto(results));
    }

    private static string Describe(ApiProblem problem) =>
        problem.Extensions.TryGetValue("errors", out var value) && value is IEnumerable<FieldError> errors
            ? string.Join(" ", errors.Select(e => $"{e.Pointer}: {e.Message}"))
            : problem.Detail ?? problem.Title;

    private static void AddVariables(AetheraDbContext db, SecretVault vault, Guid org, Application app, IReadOnlyList<ImportedVariable> variables)
    {
        var prefix = $"{app.Slug}_{app.Id.ToString("N")[^6..]}_";
        foreach (var (index, v) in variables.Index())
        {
            // A secret name holds 200 characters; a key may be longer than what is left of that.
            var name = prefix + v.Key;
            if (name.Length > 200) name = $"{name[..190]}_{index}";
            var secret = v.IsSecret ? vault.Create(org, name, null, v.Value, workloadId: app.Id) : null;
            db.EnvironmentVariables.Add(new EnvironmentVariable
            {
                WorkloadId = app.Id, Key = v.Key, Value = secret is null ? v.Value : null, SecretId = secret?.Id, IsBuildTime = v.IsBuildTime,
                IsRuntime = v.IsRuntime,
            });
        }
    }

    private static async Task AddDomainsAsync(
        AetheraDbContext db, Guid org, Application app, IReadOnlyList<ImportedDomain> domains, List<string> warnings, CancellationToken ct)
    {
        var added = new HashSet<(string, string)>();
        foreach (var item in domains)
        {
            if (!HostnameRules.TryNormalize(item.Hostname, allowWildcard: false, out var hostname, out _) || !DomainRules.TryNormalizePath(item.PathPrefix, out var path))
            {
                warnings.Add($"The domain '{item.Hostname}' is not valid and was not added.");
                continue;
            }

            if (!added.Add((hostname, path))) continue;
            try
            {
                var service = app.SourceKind == ApplicationSourceKind.Compose ? item.ComposeService : null;
                await DomainEndpoints.ValidateOptionsAsync(db, org, app, hostname, service, null, false, false, null, ct);
                await DomainEndpoints.EnsureFreeAsync(db, hostname, path, null, ct);
                var domain = new WorkloadDomain
                {
                    WorkloadId = app.Id, ServerId = app.ServerId, PathPrefix = path, HttpsEnabled = item.Https, ComposeService = service,
                    IsPrimary = !db.Domains.Local.Any(d => d.WorkloadId == app.Id && d.IsPrimary),
                };
                domain.SetHostname(hostname);
                db.Domains.Add(domain);
            }
            catch (ApiProblemException ex)
            {
                warnings.Add($"The domain '{hostname}' was not added: {Describe(ex.Problem)}");
            }
        }
    }

    private static async Task<ProjectEnvironment> EnsureEnvironmentAsync(
        AetheraDbContext db, Guid org, IAuditLog audit, string projectName, string environmentName, CancellationToken ct)
    {
        var projectSlug = Slug.FromName(projectName);
        var project = await db.ProjectsOf(org).Include(p => p.Environments).FirstOrDefaultAsync(p => p.Slug == projectSlug, ct);
        var isNewProject = project is null;
        project ??= new Project { OrganizationId = org, Name = projectName, Slug = projectSlug, Description = "Imported from Coolify." };

        var slug = Slug.FromName(environmentName);
        var environment = project.Environments.FirstOrDefault(e => e.Slug == slug);
        if (environment is null)
        {
            environment = new ProjectEnvironment
            {
                ProjectId = project.Id, Project = project, Name = environmentName, Slug = slug, IsProduction = slug == "production",
            };
            project.Environments.Add(environment);
            if (isNewProject) db.Projects.Add(project);
            else db.Environments.Add(environment);
            await audit.RecordAsync(isNewProject ? "project.created" : "environment.created", isNewProject ? "project" : "environment",
                isNewProject ? project.Id : environment.Id, new { name = isNewProject ? projectName : environmentName, source = "coolify" }, ct);
        }

        return environment;
    }

    /// <summary>Coolify applications name their environment by number; the names come from the projects.</summary>
    private static async Task<Dictionary<long, Source>> EnvironmentsAsync(ICoolifyApi coolify, CoolifySource source, CancellationToken ct)
    {
        var result = new Dictionary<long, Source>();
        foreach (var project in (await coolify.ListAsync(source, "projects", ct)).OfType<JsonObject>().Take(MaxProjects))
        {
            if (Uuid(project) is not { } uuid) continue;
            var projectName = CoolifyMapper.Text(project, "name") ?? uuid;
            foreach (var environment in (await coolify.ListAsync(source, $"projects/{uuid}/environments", ct)).OfType<JsonObject>())
                if (Id(environment, "id") is { } id)
                    result[id] = new(projectName, CoolifyMapper.Text(environment, "name") ?? "production");
        }

        return result;
    }

    private static async Task<IReadOnlyList<CoolifyOtherDto>> OthersAsync(
        ICoolifyApi coolify, CoolifySource source, string path, string typeProperty, Dictionary<long, Source> environments, CancellationToken ct) =>
        (await coolify.ListAsync(source, path, ct)).OfType<JsonObject>().Select(o =>
        {
            var (project, environment) = Where(environments, o);
            return new CoolifyOtherDto(CoolifyMapper.Text(o, "name") ?? "?", CoolifyMapper.Text(o, typeProperty) ?? "?", project, environment);
        }).ToList();

    private static (string Project, string Environment) Where(Dictionary<long, Source> environments, JsonObject resource) =>
        Id(resource, "environment_id") is { } id && environments.TryGetValue(id, out var at) ? (at.ProjectName, at.EnvironmentName) : ("Coolify", "production");

    private static long? Id(JsonObject o, string property) => long.TryParse(CoolifyMapper.Text(o, property), out var id) ? id : null;

    /// <summary>An identifier that is safe to put in a path of the Coolify API.</summary>
    private static string? Uuid(JsonObject o) =>
        CoolifyMapper.Text(o, "uuid") is { Length: <= 64 } uuid && uuid.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? uuid : null;
}
