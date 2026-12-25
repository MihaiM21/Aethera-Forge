namespace Aethera.Domain;

/// <summary>
/// Which registry an image reference and a registry URL point at. A registry's password is only ever used for images of that registry
/// (ADR 0006): Docker sends the credential it is given to whatever host the reference names.
/// </summary>
public static class RegistryHosts
{
    public const string DockerHub = "docker.io";

    private static readonly string[] DockerHubAliases = [DockerHub, "index.docker.io", "registry-1.docker.io", "registry.hub.docker.com"];

    /// <summary>
    /// The registry an image reference is on, the way Docker decides it: the first path segment when it has a dot, a colon or an upper case
    /// letter or is <c>localhost</c>, else Docker Hub.
    /// </summary>
    public static string OfReference(string reference)
    {
        var slash = reference.IndexOf('/');
        if (slash <= 0) return DockerHub;
        var first = reference[..slash];
        var isHost = first.Contains('.') || first.Contains(':') || first == "localhost" || first.Any(char.IsUpper);
        return isHost ? Canonical(first) : DockerHub;
    }

    /// <summary>The registry a configured registry URL (<c>ghcr.io</c>, <c>https://registry.example.com:5000/v2/</c>) points at.</summary>
    public static string OfUrl(string url)
    {
        var text = url.Trim();
        return Uri.TryCreate(text.Contains("://", StringComparison.Ordinal) ? text : "https://" + text, UriKind.Absolute, out var uri)
            ? Canonical(uri.Authority)
            : Canonical(text);
    }

    /// <summary>Null when the registry at <paramref name="registryUrl"/> serves <paramref name="image"/>, else the reason.</summary>
    public static string? Refusal(string registryUrl, string image)
    {
        var registry = OfUrl(registryUrl);
        var named = OfReference(image);
        if (string.Equals(registry, named, StringComparison.OrdinalIgnoreCase)) return null;
        return registry == DockerHub
            ? $"The selected registry is Docker Hub, but the image is on {named}."
            : $"The selected registry is {registry}, but the image is on {named}. Write the image as {registry}/<name>, or select another registry.";
    }

    private static string Canonical(string host)
    {
        var lower = host.TrimEnd('/').ToLowerInvariant();
        if (lower.EndsWith(":443", StringComparison.Ordinal)) lower = lower[..^4];
        return DockerHubAliases.Contains(lower, StringComparer.Ordinal) ? DockerHub : lower;
    }
}
