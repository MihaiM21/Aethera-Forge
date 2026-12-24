namespace Aethera.Domain;

/// <summary>
/// Container labels that steer the reverse proxy. Only Aethera (and an administrator's custom labels) may set them: a label of an
/// image or a compose file could otherwise route another application's host to its own container (ADR 0006).
/// </summary>
public static class RoutingLabels
{
    /// <summary>True for a Traefik label that does anything; <c>traefik.enable=false</c> only opts out and is allowed.</summary>
    public static bool IsRouting(string key, string? value) =>
        key.StartsWith("traefik.", StringComparison.OrdinalIgnoreCase)
        && !(key.Equals("traefik.enable", StringComparison.OrdinalIgnoreCase) && string.Equals(value?.Trim(), "false", StringComparison.OrdinalIgnoreCase));

    /// <summary>The routing labels an image brings that the container's own labels do not override, sorted.</summary>
    public static IReadOnlyList<string> Foreign(IReadOnlyDictionary<string, string> image, IReadOnlyDictionary<string, string>? own) =>
        [.. image.Where(l => IsRouting(l.Key, l.Value) && own?.ContainsKey(l.Key) != true).Select(l => l.Key).Order(StringComparer.Ordinal)];
}
