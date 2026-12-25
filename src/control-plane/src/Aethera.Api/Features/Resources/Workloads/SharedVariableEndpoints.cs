using Aethera.Api.Features.Resources.Secrets;
using Aethera.Api.Http;
using Aethera.Api.Http.Errors;
using Aethera.Api.Http.Pagination;
using Aethera.Domain;
using Aethera.Infrastructure.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;

namespace Aethera.Api.Features.Resources.Workloads;

public sealed record CreateSharedVariableRequest
{
    public string? Key { get; init; }
    public string? Value { get; init; }

    /// <summary>A secret of the organization, this project or this environment (<c>POST /secrets</c>).</summary>
    public Guid? SecretId { get; init; }
}

public sealed record UpdateSharedVariableRequest
{
    public string? Value { get; init; }
    public Guid? SecretId { get; init; }
}

/// <param name="Reference">What an application variable writes to use it.</param>
public sealed record SharedVariableResponse(
    Guid Id, Guid ProjectId, Guid? EnvironmentId, string Key, string Value, bool IsSecret, Guid? SecretId, string? SecretName, string Reference,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed class CreateSharedVariableValidator : AbstractValidator<CreateSharedVariableRequest>
{
    public CreateSharedVariableValidator()
    {
        RuleFor(x => x.Key).NotEmpty().MaximumLength(255).Must(k => k is null || EnvironmentVariable.IsValidKey(k)).WithErrorCode("pattern")
            .WithMessage("Must start with a letter or underscore and contain only letters, digits and underscores.");
        RuleFor(x => x.Value).MaximumLength(EnvVarRules.MaxValueLength);
        RuleFor(x => x).Custom((x, context) =>
        {
            if ((x.Value is null) == (x.SecretId is null))
                context.AddFailure(new FluentValidation.Results.ValidationFailure(x.Value is null ? "Value" : "SecretId",
                    "Provide exactly one of value (a plain value) and secretId (a reference to a secret).") { ErrorCode = x.Value is null ? "required" : "not_unique" });
        });
    }
}

public sealed class UpdateSharedVariableValidator : AbstractValidator<UpdateSharedVariableRequest>
{
    public UpdateSharedVariableValidator() => RuleFor(x => x.Value).MaximumLength(EnvVarRules.MaxValueLength);
}

/// <summary>Shared variables of a project (<c>/projects/{id}/variables</c>) and of an environment (<c>/environments/{id}/variables</c>).</summary>
internal static class SharedVariableEndpoints
{
    private static readonly SortDefinition<SharedVariable> Sorts = new SortDefinition<SharedVariable>("key")
        .Add("key", v => v.Key).Add("createdAt", v => v.CreatedAt).Add("updatedAt", v => v.UpdatedAt);

    /// <summary>Where a set of variables lives.</summary>
    private sealed record Scope(Guid ProjectId, Guid? EnvironmentId);

    public static void Map(IEndpointRouteBuilder api)
    {
        Map(api, "projects", "Project", isEnvironment: false);
        Map(api, "environments", "Environment", isEnvironment: true);
    }

    private static void Map(IEndpointRouteBuilder api, string collection, string name, bool isEnvironment)
    {
        var group = api.MapGroup($"/{collection}/{{scopeId:guid}}/variables").WithTags("Shared variables");

        group.MapGet("/", (Guid scopeId, HttpContext http, AetheraDbContext db, ICurrentActor actor, KeysetCursor cursors, [AsParameters] PageRequest page,
                string? sort, CancellationToken ct) => List(isEnvironment, scopeId, http, db, actor, cursors, page, sort, ct))
            .WithName($"list{name}Variables").RequireRead();

        group.MapPost("/", (Guid scopeId, CreateSharedVariableRequest request, AetheraDbContext db, ICurrentActor actor, IAuditLog audit,
                CancellationToken ct) => Create(isEnvironment, scopeId, request, db, actor, audit, ct))
            .WithName($"create{name}Variable").Validate<CreateSharedVariableRequest>().RequireWrite();

        group.MapPatch("/{variableId:guid}", (Guid scopeId, Guid variableId, PatchRequest<UpdateSharedVariableRequest> patch, AetheraDbContext db,
                ICurrentActor actor, IAuditLog audit, CancellationToken ct) => Update(isEnvironment, scopeId, variableId, patch, db, actor, audit, ct))
            .WithName($"update{name}Variable").Accepts<UpdateSharedVariableRequest>("application/merge-patch+json", "application/json")
            .ValidatePatch<UpdateSharedVariableRequest>().RequireWrite();

        group.MapDelete("/{variableId:guid}", (Guid scopeId, Guid variableId, AetheraDbContext db, ICurrentActor actor, IAuditLog audit,
                CancellationToken ct) => Delete(isEnvironment, scopeId, variableId, db, actor, audit, ct))
            .WithName($"delete{name}Variable").RequireWrite();
    }

    private static async Task<Ok<Page<SharedVariableResponse>>> List(
        bool isEnvironment, Guid scopeId, HttpContext http, AetheraDbContext db, ICurrentActor actor, KeysetCursor cursors, PageRequest page, string? sort,
        CancellationToken ct)
    {
        http.RejectUnknownQuery();
        var scope = await ScopeAsync(db, actor.Org(), isEnvironment, scopeId, ct);
        var query = In(db.SharedVariables.AsNoTracking().Include(v => v.Secret), scope);
        var (items, next) = await Sorts.PageAsync(query, sort, page, cursors, $"scope={scopeId}", ct);
        return TypedResults.Ok(new Page<SharedVariableResponse>(items.Select(ToResponse).ToList(), next));
    }

    private static async Task<Created<SharedVariableResponse>> Create(
        bool isEnvironment, Guid scopeId, CreateSharedVariableRequest request, AetheraDbContext db, ICurrentActor actor, IAuditLog audit,
        CancellationToken ct)
    {
        var org = actor.Org();
        var scope = await ScopeAsync(db, org, isEnvironment, scopeId, ct);
        var key = request.Key!.Trim();
        if (await In(db.SharedVariables, scope).AnyAsync(v => v.Key == key, ct))
            throw new ApiProblemException(ApiProblems.AlreadyExists("shared_variable", $"The variable '{key}' already exists."));

        var secret = request.SecretId is { } secretId ? await RequireSecretAsync(db, actor, org, scope, secretId, ct) : null;
        var variable = new SharedVariable
        {
            ProjectId = scope.ProjectId, EnvironmentId = scope.EnvironmentId, Key = key, Value = request.Value, SecretId = secret?.Id, Secret = secret,
        };
        db.SharedVariables.Add(variable);
        await audit.RecordAsync("shared_variable.created", "shared_variable", variable.Id,
            new { projectId = scope.ProjectId, environmentId = scope.EnvironmentId, variable = key, backing = secret is null ? "plain" : "secret" }, ct);

        var path = isEnvironment ? ResourceHttp.Path("environments", scopeId) : ResourceHttp.Path("projects", scopeId);
        return TypedResults.Created($"{path}/variables/{variable.Id}", ToResponse(variable));
    }

    private static async Task<Ok<SharedVariableResponse>> Update(
        bool isEnvironment, Guid scopeId, Guid variableId, PatchRequest<UpdateSharedVariableRequest> patch, AetheraDbContext db, ICurrentActor actor,
        IAuditLog audit, CancellationToken ct)
    {
        var org = actor.Org();
        var scope = await ScopeAsync(db, org, isEnvironment, scopeId, ct);
        var variable = await FindAsync(db, scope, variableId, ct);
        var body = patch.Body;
        if (body.Value is not null && body.SecretId is not null)
            throw new ApiProblemException(ApiProblems.Validation([FieldError.AtPointer("/secretId", "not_unique", "Provide either value or secretId, not both.")]));

        if (body.Value is not null)
        {
            (variable.Value, variable.SecretId, variable.Secret) = (body.Value, null, null);
        }
        else if (body.SecretId is { } secretId)
        {
            var secret = await RequireSecretAsync(db, actor, org, scope, secretId, ct);
            (variable.Value, variable.SecretId, variable.Secret) = (null, secret.Id, secret);
        }
        else if (patch.Has("value") || patch.Has("secretId"))
        {
            throw new ApiProblemException(ApiProblems.Validation([FieldError.AtPointer("/value", "required", "A variable needs a value or a secretId.")]));
        }

        await audit.RecordAsync("shared_variable.updated", "shared_variable", variable.Id,
            new { variable = variable.Key, backing = variable.SecretId is null ? "plain" : "secret" }, ct);
        return TypedResults.Ok(ToResponse(variable));
    }

    private static async Task<NoContent> Delete(
        bool isEnvironment, Guid scopeId, Guid variableId, AetheraDbContext db, ICurrentActor actor, IAuditLog audit, CancellationToken ct)
    {
        var scope = await ScopeAsync(db, actor.Org(), isEnvironment, scopeId, ct);
        var variable = await FindAsync(db, scope, variableId, ct);
        db.SharedVariables.Remove(variable);
        await audit.RecordAsync("shared_variable.deleted", "shared_variable", variable.Id, new { variable = variable.Key }, ct);
        return TypedResults.NoContent();
    }

    private static async Task<Scope> ScopeAsync(AetheraDbContext db, Guid org, bool isEnvironment, Guid id, CancellationToken ct)
    {
        if (isEnvironment)
        {
            var environment = await db.FindEnvironmentAsync(org, id, ct) ?? throw new ApiProblemException(ApiProblems.NotFound("environment", id));
            return new(environment.ProjectId, environment.Id);
        }

        if (!await db.ProjectsOf(org).AnyAsync(p => p.Id == id, ct)) throw new ApiProblemException(ApiProblems.NotFound("project", id));
        return new(id, null);
    }

    private static IQueryable<SharedVariable> In(IQueryable<SharedVariable> query, Scope scope) =>
        query.Where(v => v.ProjectId == scope.ProjectId && v.EnvironmentId == scope.EnvironmentId);

    private static async Task<SharedVariable> FindAsync(AetheraDbContext db, Scope scope, Guid id, CancellationToken ct) =>
        await In(db.SharedVariables.Include(v => v.Secret), scope).FirstOrDefaultAsync(v => v.Id == id, ct)
        ?? throw new ApiProblemException(ApiProblems.NotFound("shared_variable", id));

    /// <summary>A secret the variable may hand to its scope: a user secret of the organization (Administrators), the project or the environment.</summary>
    private static async Task<Secret> RequireSecretAsync(AetheraDbContext db, ICurrentActor actor, Guid org, Scope scope, Guid secretId, CancellationToken ct)
    {
        ManagedSecrets.RequireTokenScope(actor);
        var secret = await db.SecretsOf(org).FirstOrDefaultAsync(s => s.Id == secretId, ct) ?? throw Lookups.BadReference("/secretId", "secret");
        if (secret.IsManaged || (secret.Scope == SecretScope.Organization && !actor.IsAdmin()))
            throw new ApiProblemException(new ApiProblem(StatusCodes.Status403Forbidden, ResourceProblemCodes.SecretBindingForbidden,
                secret.IsManaged ? "This secret is managed by another resource." : "Organization-wide secrets can only be shared by an Administrator."));

        var usable = secret.Scope switch
        {
            SecretScope.Organization => true,
            SecretScope.Project => secret.ProjectId == scope.ProjectId,
            SecretScope.Environment => secret.EnvironmentId == scope.EnvironmentId,
            _ => false,
        };
        return usable
            ? secret
            : throw new ApiProblemException(ApiProblems.Validation([FieldError.AtPointer("/secretId", "scope_mismatch",
                "This secret belongs to a different project, environment or application.")]));
    }

    /// <summary>
    /// What writing <paramref name="value"/> into an application's variable needs. An API token may refer to a shared variable only when it is a
    /// plain one, or with <c>secrets:write</c>, exactly as for binding a secret. Services do not read references.
    /// </summary>
    public static async Task EnsureReferencesAllowedAsync(AetheraDbContext db, ICurrentActor actor, Workload workload, string? value, CancellationToken ct)
    {
        var references = SharedVariableReferences.Find(value);
        if (references.Count == 0) return;
        if (workload is not Application)
            throw new ApiProblemException(ApiProblems.Validation([FieldError.AtPointer("/value", "not_applicable",
                "Only application variables can refer to shared variables.")]));
        if (actor.ApiTokenId is null) return;

        var shared = await Aethera.Infrastructure.Deployments.SharedVariableSet.LoadAsync(db, workload.EnvironmentId, ct);
        if (references.Any(r => shared.Find(r) is not { SecretId: null })) ManagedSecrets.RequireTokenScope(actor);
    }

    private static SharedVariableResponse ToResponse(SharedVariable v) => new(
        v.Id, v.ProjectId, v.EnvironmentId, v.Key, v.SecretId is null ? v.Value ?? "" : SecretResponses.Mask, v.SecretId is not null, v.SecretId,
        v.Secret?.Name, $"{{{{{(v.EnvironmentId is null ? "project" : "environment")}.{v.Key}}}}}", v.CreatedAt, v.UpdatedAt);
}
