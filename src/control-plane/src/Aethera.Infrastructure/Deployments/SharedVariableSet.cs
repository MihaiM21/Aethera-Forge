using Aethera.Domain;
using Aethera.Engine.Deployments;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Aethera.Infrastructure.Deployments;

/// <summary>The shared variables one application can refer to: those of its project and of its environment.</summary>
public sealed class SharedVariableSet(IReadOnlyList<SharedVariable> rows)
{
    public static SharedVariableSet Empty { get; } = new([]);

    public static async Task<SharedVariableSet> LoadAsync(AetheraDbContext db, Guid environmentId, CancellationToken ct)
    {
        var projectId = await db.Environments.IgnoreQueryFilters().Where(e => e.Id == environmentId).Select(e => e.ProjectId).FirstOrDefaultAsync(ct);
        return new(await db.SharedVariables.AsNoTracking().Include(v => v.Secret)
            .Where(v => v.ProjectId == projectId && (v.EnvironmentId == null || v.EnvironmentId == environmentId))
            .ToListAsync(ct));
    }

    public SharedVariable? Find(SharedVariableReference reference) => rows.FirstOrDefault(v =>
        v.Key == reference.Key && (v.EnvironmentId is null) == (reference.Scope == SharedScope.Project));

    /// <summary>The snapshot entry of a variable: plain references are filled in, secret ones stay references to secret versions.</summary>
    /// <exception cref="UnsupportedSourceException">A referenced shared variable does not exist.</exception>
    public EnvEntry Entry(EnvironmentVariable variable)
    {
        if (variable.SecretId is { } secretId)
            return new(variable.Key, null, secretId, variable.Secret?.CurrentVersion, variable.IsBuildTime, variable.IsRuntime);
        var references = SharedVariableReferences.Find(variable.Value);
        if (references.Count == 0) return new(variable.Key, variable.Value, null, null, variable.IsBuildTime, variable.IsRuntime);

        var resolved = references.Select(r => (Reference: r, Shared: Find(r) ?? throw new UnsupportedSourceException("variable.reference_unknown",
            $"The variable '{variable.Key}' refers to {r.Token}, but there is no such shared variable."))).ToList();
        if (resolved.All(r => r.Shared.SecretId is null))
        {
            var plain = SharedVariableReferences.Expand(variable.Value!, r => Find(r)?.Value ?? "");
            return new(variable.Key, plain, null, null, variable.IsBuildTime, variable.IsRuntime);
        }

        // The whole value is one secret: an ordinary secret entry.
        if (resolved is [var only] && only.Reference.Token == variable.Value)
            return new(variable.Key, null, only.Shared.SecretId, only.Shared.Secret?.CurrentVersion, variable.IsBuildTime, variable.IsRuntime);

        return new(variable.Key, variable.Value, null, null, variable.IsBuildTime, variable.IsRuntime, resolved.Select(r =>
            new VariableReference(r.Reference.Token, r.Shared.Value, r.Shared.SecretId, r.Shared.Secret?.CurrentVersion)).ToList());
    }
}
