using System.Text.RegularExpressions;

namespace Aethera.Domain;

/// <summary>
/// The server a Git credential belongs to (ADR 0006): a token, password or key is only ever used for repositories on that server, so
/// nobody can point a credential they may not read at a server of their own.
/// <para>
/// The stored form is <c>host</c> or <c>host:port</c> (lower case, the port only when it is not the default one of the URL), and
/// <c>http://host[:port]</c> for a server that is deliberately reached over plain HTTP.
/// </para>
/// <para>
/// Parsing is strict on purpose: an address that .NET, Go, git and curl could read differently (a backslash, an escape or a second
/// <c>@</c> in the authority) is not an address at all here.
/// </para>
/// </summary>
public static partial class GitCredentialHost
{
    private const string HostPattern = @"(?:[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?\.?|\[[0-9A-Fa-f:.]+\])";

    [GeneratedRegex(@"\A(?<scheme>https?|ssh|git)://(?:(?<user>[A-Za-z0-9._~-]+)(?::(?<password>[^@/\\?#\s]*))?@)?(?<host>" + HostPattern + @")(?::(?<port>[0-9]{1,5}))?(?:[/?#][^\\\s]*)?\z",
        RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"\A(?<user>[A-Za-z0-9._][A-Za-z0-9._-]*)@(?<host>" + HostPattern + @"):[^\\\s]+\z")]
    private static partial Regex ScpPattern();

    [GeneratedRegex(@"\A(?:(?<scheme>https?)://)?(?<host>" + HostPattern + @")(?::(?<port>[0-9]{1,5}))?/?\z", RegexOptions.IgnoreCase)]
    private static partial Regex InputPattern();

    /// <summary>A repository address: the scheme (<c>ssh</c> for <c>git@host:path</c>), the lower case host and a non-default port.</summary>
    public readonly record struct Address(string Scheme, string Host, int? Port, bool HasPassword)
    {
        public string Authority => Port is { } port ? $"{Host}:{port}" : Host;
    }

    /// <summary>The host a user typed (<c>github.com</c>, <c>https://git.example.com:8443/</c>) in its stored form, or null when it is not one.</summary>
    public static string? Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > 260) return null;
        var match = InputPattern().Match(input.Trim());
        if (!match.Success) return null;
        var scheme = match.Groups["scheme"].Value.ToLowerInvariant();
        if (!TryPort(match.Groups["port"], scheme.Length == 0 ? "https" : scheme, out var port)) return null;
        var authority = new Address(scheme, Lower(match.Groups["host"].Value), port, false).Authority;
        return scheme == "http" ? "http://" + authority : authority;
    }

    public static Address? Parse(string? repositoryUrl)
    {
        if (string.IsNullOrEmpty(repositoryUrl)) return null;
        var match = UrlPattern().Match(repositoryUrl);
        if (match.Success)
        {
            var scheme = match.Groups["scheme"].Value.ToLowerInvariant();
            return TryPort(match.Groups["port"], scheme, out var port)
                ? new Address(scheme, Lower(match.Groups["host"].Value), port, match.Groups["password"].Success)
                : null;
        }

        if (repositoryUrl.Contains("://", StringComparison.Ordinal)) return null;
        match = ScpPattern().Match(repositoryUrl);
        return match.Success ? new Address("ssh", Lower(match.Groups["host"].Value), null, false) : null;
    }

    /// <summary>The value to store for a credential of <paramref name="provider"/> when the request names no host; null = it must.</summary>
    public static string? DefaultFor(GitProvider provider) => provider switch
    {
        GitProvider.GitHub => "github.com",
        GitProvider.GitLab => "gitlab.com",
        _ => null,
    };

    /// <summary>
    /// Null when a credential of <paramref name="kind"/> bound to <paramref name="host"/> may be used for <paramref name="repositoryUrl"/>,
    /// else the reason (safe to show: it names no secret).
    /// </summary>
    public static string? Refusal(string? host, GitCredentialKind kind, string? repositoryUrl)
    {
        if (string.IsNullOrEmpty(host))
            return "This Git credential has no host yet. An administrator sets the host it belongs to before it can be used.";
        if (Parse(repositoryUrl) is not { } address)
            return "The repository URL cannot be used with a Git credential: use https://host/path, ssh://user@host/path or user@host:path.";
        if (address.HasPassword)
            return "The repository URL contains a password. Remove it: the Git credential provides it.";

        var allowsHttp = host.StartsWith("http://", StringComparison.Ordinal);
        var expected = allowsHttp ? host["http://".Length..] : host;
        if (!string.Equals(address.Authority, expected, StringComparison.Ordinal))
            return $"This Git credential belongs to {expected}, but the repository is on {address.Authority}.";
        if (kind == GitCredentialKind.GitHubApp && address.Scheme != "https")
            return "A GitHub App clones over HTTPS only: use https://github.com/owner/repository.git.";
        if (kind != GitCredentialKind.DeployKey && address.Scheme == "http" && !allowsHttp)
            return $"This Git credential is not sent over plain HTTP. Use https, or set the credential's host to http://{expected}.";
        return null;
    }

    private static bool TryPort(Group group, string scheme, out int? port)
    {
        port = null;
        if (!group.Success) return true;
        if (!int.TryParse(group.Value, out var number) || number is < 1 or > 65535) return false;
        var standard = scheme switch { "https" => 443, "http" => 80, "ssh" => 22, "git" => 9418, _ => 0 };
        if (number != standard) port = number;
        return true;
    }

    private static string Lower(string host) => host.TrimEnd('.').ToLowerInvariant();
}
