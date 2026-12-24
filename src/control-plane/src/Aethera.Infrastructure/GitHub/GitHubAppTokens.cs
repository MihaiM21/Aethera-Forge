using Aethera.Domain;
using Aethera.Infrastructure.Previews;

namespace Aethera.Infrastructure.GitHub;

/// <summary>Installation tokens for a Git credential of kind <see cref="GitCredentialKind.GitHubApp"/>, each limited to one repository.</summary>
public static class GitHubAppTokens
{
    private static readonly Dictionary<string, string> Clone = new() { ["contents"] = "read" };
    private static readonly Dictionary<string, string> Comment = new() { ["pull_requests"] = "write" };

    /// <summary>
    /// A read-only token for cloning <paramref name="repositoryUrl"/>. Null when the repository belongs to another account than the installation
    /// (the fork of a pull request): it is then cloned without any credential.
    /// </summary>
    public static async Task<string?> ForCloneAsync(
        GitHubAppClient client, GitCredential credential, string privateKey, string repositoryUrl, CancellationToken ct)
    {
        var (owner, name) = Repository(repositoryUrl);
        if (credential.GitHubAccount is { } account && !string.Equals(owner, account, StringComparison.OrdinalIgnoreCase)) return null;
        var (appId, installation) = Require(credential);
        return await client.CreateTokenAsync(appId, privateKey, installation, name, Clone, ct);
    }

    /// <summary>A token that may only comment on pull requests of <paramref name="repositoryUrl"/>.</summary>
    public static Task<string> ForCommentAsync(
        GitHubAppClient client, GitCredential credential, string privateKey, string repositoryUrl, CancellationToken ct)
    {
        var (appId, installation) = Require(credential);
        return client.CreateTokenAsync(appId, privateKey, installation, Repository(repositoryUrl).Name, Comment, ct);
    }

    private static (long AppId, long Installation) Require(GitCredential credential) =>
        credential is { GitHubAppId: { } app, GitHubInstallationId: { } installation }
            ? (app, installation)
            : throw new GitHubApiException("The GitHub App is not installed yet. Install it from Settings > Git credentials.");

    private static (string Owner, string Name) Repository(string url) =>
        RepositoryAddress.Parse(url)?.Path.Split('/') is [var owner, var name]
            ? (owner, name)
            : throw new GitHubApiException("The repository address is not owner/name.");
}
