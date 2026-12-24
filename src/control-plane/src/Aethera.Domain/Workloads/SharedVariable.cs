using System.Text.RegularExpressions;

namespace Aethera.Domain;

/// <summary>
/// A variable of a project, or of one environment of it, that application variables use by reference: <c>{{project.NAME}}</c> or
/// <c>{{environment.NAME}}</c>. Nothing receives it without referring to it.
/// </summary>
public class SharedVariable : MutableEntity
{
    public Guid ProjectId { get; set; }
    public Project Project { get; set; } = null!;

    /// <summary>Null = a project variable.</summary>
    public Guid? EnvironmentId { get; set; }
    public ProjectEnvironment? Environment { get; set; }

    public required string Key { get; set; }

    /// <summary>Plain value; null when <see cref="SecretId"/> is used.</summary>
    public string? Value { get; set; }
    public Guid? SecretId { get; set; }
    public Secret? Secret { get; set; }
}

public enum SharedScope
{
    Project = 0,
    Environment = 1,
}

/// <summary>One <c>{{project.NAME}}</c> or <c>{{environment.NAME}}</c> in a value.</summary>
public readonly record struct SharedVariableReference(string Token, SharedScope Scope, string Key);

public static partial class SharedVariableReferences
{
    [GeneratedRegex(@"\{\{\s*(project|environment)\.([A-Za-z_][A-Za-z0-9_]*)\s*\}\}")]
    private static partial Regex Pattern();

    public static IReadOnlyList<SharedVariableReference> Find(string? value) =>
        value is null || !value.Contains("{{", StringComparison.Ordinal) ? [] : [.. Pattern().Matches(value).Select(Read).DistinctBy(r => r.Token)];

    /// <summary>Replaces every reference in one pass: what is inserted is never expanded again.</summary>
    public static string Expand(string template, Func<SharedVariableReference, string> value) => Pattern().Replace(template, m => value(Read(m)));

    private static SharedVariableReference Read(Match m) =>
        new(m.Value, m.Groups[1].Value == "project" ? SharedScope.Project : SharedScope.Environment, m.Groups[2].Value);
}
