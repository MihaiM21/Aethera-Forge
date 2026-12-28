using System.Text.Json.Nodes;
using Aethera.Api.Features.Placement;
using Aethera.Api.Features.Resources;
using Aethera.Api.Features.Resources.DomainNames;
using Aethera.Api.Features.Resources.Secrets;
using Aethera.Api.Features.Resources.Services;
using Aethera.Api.Features.Resources.Trust;
using Aethera.Api.Features.Resources.Workloads;
using Aethera.Api.Features.ScheduledTasks;
using Aethera.Api.Http;
using Aethera.Api.Http.Errors;
using Aethera.Api.Security;
using Aethera.Domain;
using Aethera.Infrastructure.Placement;
using Aethera.Infrastructure.Deployments;
using Aethera.Infrastructure.Imports;
using Aethera.Infrastructure.Persistence;
using Aethera.Infrastructure.Scheduling;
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

    /// <summary>The <c>sourceId</c> of the databases to create: same image and credentials, empty volumes.</summary>
    public List<string>? DatabaseIds { get; init; }

    /// <summary>The <c>sourceId</c> of the one-click services to create, as compose applications.</summary>
    public List<string>? ServiceIds { get; init; }

    /// <summary>Used by the applications whose repository is on the credential's host (for example a connected GitHub App).</summary>
    public Guid? GitCredentialId { get; init; }

    /// <summary>Also add the domains Coolify serves. Their certificates need DNS to point at the new server, so this is off by default.</summary>
    public bool? IncludeDomains { get; init; }

    /// <summary>
    /// Publish the same host ports as in Coolify. Off by default: on the same server Coolify holds them, and a deployment would fail. Never
    /// applies to databases, nor to compose files in a repository.
    /// </summary>
    public bool? IncludePublishedPorts { get; init; }
}

public sealed record CoolifyApplicationDto(
    string SourceId, string Name, string Project, string Environment, string SourceKind, string? Repository, string? Branch, string? Image,
    IReadOnlyList<string> Domains, int Variables, int Secrets, IReadOnlyList<string> HiddenVariables, IReadOnlyList<string> Warnings, string? Unsupported,
    IReadOnlyList<string> Volumes, int ScheduledTasks, IReadOnlyList<string> PublishedPorts, Guid? ImportedId);

/// <summary>A one-click service. It becomes a compose application.</summary>
/// <param name="ImportedId">The application it was already imported as.</param>
public sealed record CoolifyServiceDto(
    string SourceId, string Name, string Type, string Project, string Environment, IReadOnlyList<string> Images, IReadOnlyList<string> Domains,
    int Variables, int Secrets, IReadOnlyList<string> HiddenVariables, IReadOnlyList<string> Volumes, int ScheduledTasks,
    IReadOnlyList<string> PublishedPorts, IReadOnlyList<string> Warnings, string? Unsupported, Guid? ImportedId);

/// <summary>A database. It becomes a service of <paramref name="TemplateKey"/> with the same image and credentials.</summary>
/// <param name="PublicPort">The port Coolify opens it to the internet on. It is imported closed.</param>
/// <param name="ImportedId">The service it was already imported as.</param>
public sealed record CoolifyDatabaseDto(
    string SourceId, string Name, string Type, string Project, string Environment, string? TemplateKey, string Image, IReadOnlyList<string> Volumes,
    int? PublicPort, IReadOnlyList<string> Warnings, string? Unsupported, Guid? ImportedId);

/// <param name="Truncated">Coolify holds more applications, services or databases than one preview lists.</param>
public sealed record CoolifyPreviewDto(
    IReadOnlyList<CoolifyApplicationDto> Applications, IReadOnlyList<CoolifyServiceDto> Services, IReadOnlyList<CoolifyDatabaseDto> Databases, bool Truncated);

/// <param name="Kind"><c>application</c>, <c>service</c> or <c>database</c>, as in Coolify.</param>
/// <param name="ApplicationId">What an application or a one-click service became.</param>
/// <param name="ServiceId">What a database became.</param>
public sealed record CoolifyImportResultDto(
    string SourceId, string Name, string Status, Guid? ApplicationId, string? Message, IReadOnlyList<string> Warnings, string Kind = "application",
    Guid? ServiceId = null);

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
        RuleFor(x => x.ApplicationIds).Must((x, _) => Chosen(x) > 0).WithErrorCode("required").WithMessage("Choose at least one application, database or service.")
            .Must((x, _) => Chosen(x) <= CoolifyImportEndpoints.MaxApplications)
            .WithErrorCode("range").WithMessage($"At most {CoolifyImportEndpoints.MaxApplications} at a time.");
    }

    private static int Chosen(CoolifyImportRequest x) => (x.ApplicationIds?.Count ?? 0) + (x.DatabaseIds?.Count ?? 0) + (x.ServiceIds?.Count ?? 0);
}

/// <summary>
/// Import from Coolify: a preview that reads and changes nothing (and returns no variable values), then creation of the chosen
/// applications, one-click services and databases with their variables, volumes (empty) and scheduled tasks (switched off). Nothing is
/// deployed and automatic deploys stay off, so Coolify keeps serving until the administrator moves over. Administrators only.
/// </summary>
internal static class CoolifyImportEndpoints
{
    /// <summary><see cref="Workload.ImportedFrom"/> of what comes from here.</summary>
    public const string SourceName = "coolify";

    public const int MaxApplications = 100;
    private const int MaxProjects = 100;

    public static void Map(IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/imports/coolify").WithTags("Imports");
        group.MapPost("/preview", Preview).WithName("previewCoolifyImport").Produces<CoolifyPreviewDto>().Validate<CoolifyConnectionRequest>()
            .WithSummary("List what a Coolify installation holds and how it would be imported (changes nothing, returns no variable values)")
            .RequireRole(AetheraPolicies.Admin).RequireScope(Scopes.Admin);
        group.MapPost("/", Import).WithName("importFromCoolify").Produces<CoolifyImportDto>().Validate<CoolifyImportRequest>()
            .WithSummary("Create the chosen Coolify applications, services and databases (nothing is deployed)")
            .RequireRole(AetheraPolicies.Admin).RequireScope(Scopes.Admin);
    }

    private sealed record Source(string ProjectName, string EnvironmentName);

    private static async Task<IResult> Preview(
        CoolifyConnectionRequest request, ICoolifyApi coolify, AetheraDbContext db, ICurrentActor actor, CancellationToken ct)
    {
        var imported = await ImportedAsync(db, actor.Org(), ct);
        var source = new CoolifySource(CoolifyClient.ApiBaseOf(request.Url)!, request.Token!);
        try
        {
            var environments = await EnvironmentsAsync(coolify, source, ct);
            var applications = new List<CoolifyApplicationDto>();
            var all = (await coolify.ListAsync(source, "applications", ct)).OfType<JsonObject>().ToList();
            foreach (var application in all.Take(MaxApplications))
            {
                if (Uuid(application) is not { } uuid) continue;
                var (mapped, volumes, tasks) = await ReadApplicationAsync(coolify, source, uuid, application, keepPorts: false, ct);
                var (project, environment) = Where(environments, application);
                applications.Add(new(
                    uuid, mapped.Request.Name!, project, environment, mapped.Request.SourceKind!, mapped.Request.GitSource?.RepositoryUrl,
                    mapped.Request.GitSource?.Branch, mapped.Request.Image?.Image,
                    mapped.Domains.Select(Address).ToList(),
                    mapped.Variables.Count, mapped.Variables.Count(v => v.IsSecret), mapped.HiddenVariables, mapped.Warnings, mapped.Unsupported,
                    volumes.Select(v => v.MountPath).ToList(), tasks.Count, mapped.PublishedPorts, imported.GetValueOrDefault(uuid)?.Id));
            }

            var services = new List<CoolifyServiceDto>();
            var allServices = (await coolify.ListAsync(source, "services", ct)).OfType<JsonObject>().ToList();
            foreach (var service in allServices.Take(MaxApplications))
            {
                if (Uuid(service) is not { } uuid) continue;
                var (mapped, tasks, warnings) = await ReadServiceAsync(coolify, source, uuid, service, keepPorts: false, ct);
                var (project, environment) = Where(environments, service);
                services.Add(new(
                    uuid, mapped.Name, mapped.Type, project, environment, mapped.Compose?.Images ?? [], mapped.Domains.Select(Address).ToList(), mapped.Variables.Count,
                    mapped.Variables.Count(v => v.IsSecret), mapped.HiddenVariables, mapped.Volumes, tasks.Count, mapped.Compose?.PublishedPorts ?? [], warnings,
                    mapped.Unsupported, imported.GetValueOrDefault(uuid)?.Id));
            }

            var databases = new List<CoolifyDatabaseDto>();
            var allDatabases = (await coolify.ListAsync(source, "databases", ct)).OfType<JsonObject>().ToList();
            foreach (var database in allDatabases.Take(MaxApplications))
            {
                if (Uuid(database) is not { } uuid) continue;
                var mapped = await ReadDatabaseAsync(coolify, source, uuid, database, ct);
                var (project, environment) = Where(environments, database);
                databases.Add(new(
                    uuid, mapped.Name, mapped.Type, project, environment, mapped.TemplateKey, mapped.Image, mapped.Volumes.Select(v => v.MountPath).ToList(),
                    mapped.PublicPort, mapped.Warnings, mapped.Unsupported, imported.GetValueOrDefault(uuid)?.Id));
            }

            return TypedResults.Ok(new CoolifyPreviewDto(applications, services, databases,
                Math.Max(all.Count, Math.Max(allServices.Count, allDatabases.Count)) > MaxApplications));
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
        var chosen = new List<(string Kind, JsonObject Resource)>();
        try
        {
            environments = await EnvironmentsAsync(coolify, source, ct);
            // Databases first: they are what the others connect to.
            foreach (var (kind, path, ids) in new[] { (DatabaseKind, "databases", request.DatabaseIds), (ServiceKind, "services", request.ServiceIds), (ApplicationKind, "applications", request.ApplicationIds) })
            {
                if (ids is not { Count: > 0 }) continue;
                var wanted = ids.ToHashSet(StringComparer.Ordinal);
                chosen.AddRange((await coolify.ListAsync(source, path, ct)).OfType<JsonObject>()
                    .Where(a => Uuid(a) is { } uuid && wanted.Contains(uuid)).Select(a => (kind, a)));
            }
        }
        catch (CoolifyException ex)
        {
            return ApiProblems.Validation([FieldError.AtPointer("/url", "coolify.unreachable", ex.Message)]);
        }

        var results = new List<CoolifyImportResultDto>();
        var imported = await ImportedAsync(db, org, ct);
        var keepPorts = request.IncludePublishedPorts == true;
        foreach (var (kind, resource) in chosen)
        {
            var uuid = Uuid(resource)!;
            var name = CoolifyMapper.Text(resource, "name") ?? uuid;
            void Report(string status, string? message, IReadOnlyList<string> notes, Guid? applicationId = null, Guid? serviceId = null) =>
                results.Add(new(uuid, name, status, applicationId, message, notes, kind, serviceId));
            try
            {
                if (imported.TryGetValue(uuid, out var earlier))
                {
                    Report("skipped", $"Already imported as '{earlier.Name}'.", []);
                    continue;
                }

                var (projectName, environmentName) = Where(environments, resource);
                var slug = Slug.FromName(name);
                async Task<ProjectEnvironment?> FreeEnvironmentAsync(IReadOnlyList<string> notes)
                {
                    var target = await EnsureEnvironmentAsync(db, org, audit, projectName, environmentName, ct);
                    if (!await db.Workloads.AnyAsync(w => w.EnvironmentId == target.Id && w.Slug == slug, ct)) return target;
                    Report("skipped", $"'{slug}' already exists in {projectName} / {environmentName}.", notes);
                    return null;
                }

                if (kind == DatabaseKind)
                {
                    var database = await ReadDatabaseAsync(coolify, source, uuid, resource, ct);
                    if (database.Unsupported is { } reason) { Report("skipped", reason, database.Warnings); continue; }
                    if (await FreeEnvironmentAsync(database.Warnings) is not { } home) continue;
                    var service = AddDatabase(db, vault, org, database, home, server!, slug, uuid);
                    await audit.RecordAsync("service.created", "service", service.Id, new
                    {
                        name, slug, environmentId = home.Id, projectId = home.ProjectId, serverId = server!.Id, template = service.TemplateKey, source = SourceName,
                    }, ct); // saves the service with all of it
                    Report("created", "Its volumes are empty. Do not deploy it before its data is moved: applications would find an empty database under the same name.",
                        database.Warnings, serviceId: service.Id);
                    continue;
                }

                ImportedApplication mapped;
                IReadOnlyList<ImportedVolume> volumes = [];
                IReadOnlyList<CreateScheduledTaskRequest> tasks;
                if (kind == ServiceKind)
                {
                    var (service, serviceTasks, notes) = await ReadServiceAsync(coolify, source, uuid, resource, keepPorts, ct);
                    if (service.Unsupported is { } reason) { Report("skipped", reason, notes); continue; }
                    mapped = new(service.Request!, service.Variables, service.Domains, service.HiddenVariables, notes, null);
                    tasks = serviceTasks;
                }
                else
                {
                    (mapped, volumes, tasks) = await ReadApplicationAsync(coolify, source, uuid, resource, keepPorts, ct);
                    if (mapped.Unsupported is { } why) { Report("skipped", why, mapped.Warnings); continue; }
                }

                var warnings = mapped.Warnings.ToList();
                if (await FreeEnvironmentAsync(warnings) is not { } environment) continue;

                var domains = request.IncludeDomains == true ? mapped.Domains : [];
                var create = mapped.Request with { EnvironmentId = environment.Id, ServerId = server!.Id, AutoDomain = domains.Count == 0 && kind != ServiceKind };
                if (credential is not null && create.GitSource is { RepositoryUrl: { } url } git)
                {
                    if (GitCredentialHost.Refusal(credential.Host, credential.Kind, url) is null) create = create with { GitSource = git with { GitCredentialId = credential.Id } };
                    else warnings.Add($"The git credential '{credential.Name}' is for another host and was not selected.");
                }

                var validation = await validator.ValidateAsync(create, ct);
                if (!validation.IsValid)
                {
                    Report("failed", string.Join(" ", validation.Errors.Select(e => $"{e.PropertyName}: {e.ErrorMessage}")), warnings);
                    continue;
                }

                var (app, placementWarnings, details) = await ApplicationEndpoints.AddAsync(create, db, actor, trust, proxy.Value, placement, capacities, ct);
                warnings.AddRange(placementWarnings);
                (app.ImportedFrom, app.ImportedId) = (SourceName, uuid);
                AddVariables(db, vault, org, app, mapped.Variables);
                foreach (var volume in volumes)
                {
                    VolumeRules.CheckName(actor, app.Slug, app.Id, volume.Name, "/volumes");
                    db.Volumes.Add(new Volume { WorkloadId = app.Id, Name = volume.Name, MountPath = volume.MountPath });
                }
                AddTasks(db, app, tasks);
                await AddDomainsAsync(db, org, app, domains, warnings, ct);
                await audit.RecordAsync("application.created", "application", app.Id, details, ct); // saves the application with all of it
                Report("created",
                    mapped.HiddenVariables.Count == 0 ? null : $"Coolify does not give out these values, set them by hand: {string.Join(", ", mapped.HiddenVariables)}.",
                    warnings, applicationId: app.Id);
            }
            catch (ApiProblemException ex)
            {
                Report("failed", Describe(ex.Problem), []);
            }
            catch (CoolifyException ex)
            {
                Report("failed", ex.Message, []);
            }
            catch (DbUpdateException)
            {
                Report("failed", "It could not be saved: a name or a domain is probably already taken.", []);
            }
            finally
            {
                db.ChangeTracker.Clear(); // what a failed one added must not be saved with the next
            }
        }

        await audit.RecordAsync("import.coolify", "", null, new
        {
            host = source.ApiBase.Host, created = results.Count(r => r.Status == "created"), skipped = results.Count(r => r.Status == "skipped"),
            failed = results.Count(r => r.Status == "failed"),
        }, ct);
        return TypedResults.Ok(new CoolifyImportDto(results));
    }

    internal static string Describe(ApiProblem problem) =>
        problem.Extensions.TryGetValue("errors", out var value) && value is IEnumerable<FieldError> errors
            ? string.Join(" ", errors.Select(e => $"{e.Pointer}: {e.Message}"))
            : problem.Detail ?? problem.Title;

    // ---- reading ------------------------------------------------------------------------------------------------------------------------

    private const string ApplicationKind = "application";
    private const string ServiceKind = "service";
    private const string DatabaseKind = "database";

    private static async Task<(ImportedApplication, List<ImportedVolume>, List<CreateScheduledTaskRequest>)> ReadApplicationAsync(
        ICoolifyApi coolify, CoolifySource source, string uuid, JsonObject application, bool keepPorts, CancellationToken ct)
    {
        var mapped = CoolifyMapper.Map(application, await coolify.ListAsync(source, $"applications/{uuid}/envs", ct), keepPorts);
        var warnings = mapped.Warnings.ToList();
        var volumes = CoolifyResourceMapper.MapStorages(await OptionalAsync(() => coolify.ObjectAsync(source, $"applications/{uuid}/storages", ct)), warnings);
        if (mapped.ComposeServices is not null) volumes = []; // the compose file declares its own
        var tasks = CoolifyResourceMapper.MapTasks(
            await OptionalAsync(() => coolify.ListAsync(source, $"applications/{uuid}/scheduled-tasks", ct)), mapped.ComposeServices, warnings);
        return (mapped with { Warnings = warnings }, volumes, tasks);
    }

    private static async Task<(ImportedService, List<CreateScheduledTaskRequest>, List<string>)> ReadServiceAsync(
        ICoolifyApi coolify, CoolifySource source, string uuid, JsonObject service, bool keepPorts, CancellationToken ct)
    {
        var mapped = CoolifyResourceMapper.MapService(service, await coolify.ListAsync(source, $"services/{uuid}/envs", ct),
            await OptionalAsync(() => coolify.ListAsync(source, $"services/{uuid}/applications", ct)),
            await OptionalAsync(() => coolify.ObjectAsync(source, $"services/{uuid}/storages", ct)), keepPorts);
        var warnings = mapped.Warnings.ToList();
        var tasks = mapped.Compose is null ? []
            : CoolifyResourceMapper.MapTasks(await OptionalAsync(() => coolify.ListAsync(source, $"services/{uuid}/scheduled-tasks", ct)), mapped.Compose.Services, warnings);
        return (mapped, tasks, warnings);
    }

    private static async Task<ImportedDatabase> ReadDatabaseAsync(ICoolifyApi coolify, CoolifySource source, string uuid, JsonObject database, CancellationToken ct) =>
        CoolifyResourceMapper.MapDatabase(database, await OptionalAsync(() => coolify.ListAsync(source, $"databases/{uuid}/envs", ct)),
            await OptionalAsync(() => coolify.ObjectAsync(source, $"databases/{uuid}/storages", ct)));

    /// <summary>A part of the API that older Coolify versions do not have: null then.</summary>
    private static async Task<T?> OptionalAsync<T>(Func<Task<T>> read) where T : JsonNode
    {
        try
        {
            return await read();
        }
        catch (CoolifyException ex) when (ex.NotFound)
        {
            return null;
        }
    }

    private static string Address(ImportedDomain d) => (d.Https ? "https://" : "http://") + d.Hostname + (d.PathPrefix == "/" ? "" : d.PathPrefix);

    private sealed record Earlier(Guid Id, string Name);

    /// <summary>What was imported before, by its identifier in Coolify.</summary>
    private static async Task<Dictionary<string, Earlier>> ImportedAsync(AetheraDbContext db, Guid org, CancellationToken ct) =>
        (await db.WorkloadsOf(org).AsNoTracking().Where(w => w.ImportedFrom == SourceName && w.ImportedId != null)
            .Select(w => new { w.ImportedId, w.Id, w.Name }).ToListAsync(ct))
        .GroupBy(w => w.ImportedId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => new Earlier(g.First().Id, g.First().Name), StringComparer.Ordinal);

    // ---- creating -----------------------------------------------------------------------------------------------------------------------

    /// <summary>A service of the engine's template that runs the same image with the same credentials, not saved yet.</summary>
    private static Service AddDatabase(
        AetheraDbContext db, SecretVault vault, Guid org, ImportedDatabase database, ProjectEnvironment environment, Server server, string slug, string uuid)
    {
        var template = ServiceTemplates.Find(database.TemplateKey)!;
        var service = ServiceFactory.Build(vault, org, environment, server, template, database.Name, slug, "Imported from Coolify.", null, database.Image, null, withData: false);
        (service.ImportedFrom, service.ImportedId, service.AutoDomainAssigned) = (SourceName, uuid, true);
        if (database.Resources is { } resources)
        {
            var runtime = new RuntimeRequest { Resources = resources };
            RuntimeMapper.Apply(service, runtime, RuntimeMapper.PresentIn(runtime));
        }

        var prefix = $"{slug}-{service.Id.ToString("N")[^8..]}-";
        foreach (var volume in database.Volumes)
            service.Volumes.Add(new Volume { WorkloadId = service.Id, Name = prefix + volume.Name, MountPath = volume.MountPath });
        db.Services.Add(service);
        AddVariables(db, vault, org, service, database.Variables);
        return service;
    }

    private static void AddTasks(AetheraDbContext db, Application app, IReadOnlyList<CreateScheduledTaskRequest> tasks)
    {
        foreach (var task in tasks)
            db.ScheduledTasks.Add(new ScheduledTask
            {
                WorkloadId = app.Id, Name = task.Name!, Command = task.Command!, ComposeService = task.ComposeService,
                Schedule = CronSchedule.Parse(task.Schedule!, "UTC").Expression, TimeZone = "UTC",
                TimeoutSeconds = task.TimeoutSeconds ?? ScheduledTaskRules.DefaultTimeoutSeconds, Enabled = false,
            });
    }

    private static void AddVariables(AetheraDbContext db, SecretVault vault, Guid org, Workload app, IReadOnlyList<ImportedVariable> variables)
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
                    WorkloadId = app.Id, ServerId = app.ServerId, PathPrefix = path, HttpsEnabled = item.Https, ComposeService = service, TargetPort = item.TargetPort,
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

    private static (string Project, string Environment) Where(Dictionary<long, Source> environments, JsonObject resource) =>
        Id(resource, "environment_id") is { } id && environments.TryGetValue(id, out var at) ? (at.ProjectName, at.EnvironmentName) : ("Coolify", "production");

    private static long? Id(JsonObject o, string property) => long.TryParse(CoolifyMapper.Text(o, property), out var id) ? id : null;

    /// <summary>An identifier that is safe to put in a path of the Coolify API.</summary>
    private static string? Uuid(JsonObject o) =>
        CoolifyMapper.Text(o, "uuid") is { Length: <= 64 } uuid && uuid.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? uuid : null;
}
