using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aethera.Domain;

namespace Aethera.Engine.Git;

/// <summary>What a verified webhook delivery says (provider-neutral). <see cref="PullRequest"/> is set for pull/merge request events (ADR 0012).</summary>
public sealed record WebhookEvent(
    string EventType, string DeliveryId, bool IsPush, string? Ref, string? Branch, string? CommitSha, string? CommitMessage,
    string? CommitAuthor, bool BranchDeleted, PullRequestEvent? PullRequest = null, IReadOnlyList<string>? ChangedPaths = null);

/// <summary>What happened to a pull request (GitHub) or merge request (GitLab).</summary>
public enum PullRequestAction
{
    /// <summary>An action that changes nothing for a preview (labels, review requests, a description edit).</summary>
    Other = 0,
    Opened = 1,
    Reopened = 2,

    /// <summary>New commits on the source branch.</summary>
    Updated = 3,
    Closed = 4,
    Merged = 5,
}

/// <param name="Number">Pull request number (GitHub) or merge request iid (GitLab).</param>
/// <param name="TargetBranch">The branch it would merge into; only pull requests into the application's branch get previews.</param>
/// <param name="SourceRepositoryUrl">Clone URL of the head repository.</param>
/// <param name="FromFork">The head repository is not the base repository.</param>
public sealed record PullRequestEvent(
    PullRequestAction Action, int Number, string? Title, string? AuthorLogin, string SourceBranch, string TargetBranch, string HeadSha,
    string SourceRepositoryUrl, bool FromFork);

/// <summary>Provider-specific webhook handling (spec section 7). Credentials for cloning are resolved elsewhere.</summary>
public interface IGitProvider
{
    GitProvider Kind { get; }

    /// <summary>Constant-time verification of the delivery against the endpoint secret.</summary>
    bool VerifySignature(IReadOnlyDictionary<string, string> headers, ReadOnlySpan<byte> body, string secret);

    /// <summary>Parses a verified delivery; null when the payload is not understood.</summary>
    WebhookEvent? Parse(IReadOnlyDictionary<string, string> headers, ReadOnlySpan<byte> body);
}

internal static class GitProviderSupport
{
    public static string? Header(IReadOnlyDictionary<string, string> headers, string name)
    {
        foreach (var (k, v) in headers)
            if (string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) return v;
        return null;
    }

    public static bool ConstantTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    public static string? BranchOf(string? gitRef) =>
        gitRef is not null && gitRef.StartsWith("refs/heads/", StringComparison.Ordinal) ? gitRef["refs/heads/".Length..] : null;

    public static string? Str(JsonElement e, params string[] path)
    {
        foreach (var p in path)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return null;
        }
        return e.ValueKind == JsonValueKind.String ? e.GetString() : null;
    }

    public static int? Int(JsonElement e, params string[] path)
    {
        foreach (var p in path)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return null;
        }
        return e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var value) ? value : null;
    }

    public static long? Long(JsonElement e, params string[] path)
    {
        foreach (var p in path)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return null;
        }
        return e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var value) ? value : null;
    }

    public static bool IsZeroSha(string? sha) => sha is not null && sha.Length > 0 && sha.All(c => c == '0');

    /// <summary>
    /// The files a push changed, or null when the payload cannot say for certain (no commits listed, a truncated list, a force push, a new
    /// branch): the caller then deploys.
    /// </summary>
    /// <param name="limit">The most commits the provider lists in one delivery.</param>
    public static IReadOnlyList<string>? ChangedPaths(JsonElement root, int limit)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("commits", out var commits) || commits.ValueKind != JsonValueKind.Array) return null;
        var listed = commits.GetArrayLength();
        if (listed == 0 || listed >= limit || Long(root, "total_commits_count") > listed) return null;
        if (True(root, "forced") || True(root, "created") || IsZeroSha(Str(root, "before"))) return null;

        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var commit in commits.EnumerateArray())
        {
            if (commit.ValueKind != JsonValueKind.Object) return null;
            foreach (var list in (string[])["added", "modified", "removed"])
            {
                if (!commit.TryGetProperty(list, out var files) || files.ValueKind != JsonValueKind.Array) return null;
                foreach (var file in files.EnumerateArray())
                    if (file.ValueKind == JsonValueKind.String) paths.Add(file.GetString()!);
            }
        }

        return [.. paths];

        static bool True(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    }

    public static JsonDocument? TryParse(ReadOnlySpan<byte> body)
    {
        try
        {
            return JsonDocument.Parse(body.ToArray());
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>GitHub: HMAC-SHA256 over the body in <c>X-Hub-Signature-256</c>.</summary>
public sealed class GitHubProvider : IGitProvider
{
    public GitProvider Kind => GitProvider.GitHub;

    public bool VerifySignature(IReadOnlyDictionary<string, string> headers, ReadOnlySpan<byte> body, string secret)
    {
        var header = GitProviderSupport.Header(headers, "X-Hub-Signature-256");
        if (header is null || !header.StartsWith("sha256=", StringComparison.Ordinal)) return false;
        var expected = "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)).ToLowerInvariant();
        return GitProviderSupport.ConstantTimeEquals(expected, header.ToLowerInvariant());
    }

    public WebhookEvent? Parse(IReadOnlyDictionary<string, string> headers, ReadOnlySpan<byte> body)
    {
        var type = GitProviderSupport.Header(headers, "X-GitHub-Event");
        var delivery = GitProviderSupport.Header(headers, "X-GitHub-Delivery");
        if (type is null || delivery is null) return null;
        if (type == "pull_request") return ParsePullRequest(type, delivery, body);
        if (type != "push") return new(type, delivery, false, null, null, null, null, null, false);

        using var doc = GitProviderSupport.TryParse(body);
        if (doc is null) return null;
        var root = doc.RootElement;
        var gitRef = GitProviderSupport.Str(root, "ref");
        var sha = GitProviderSupport.Str(root, "after");
        var deleted = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("deleted", out var d) && d.ValueKind == JsonValueKind.True;
        return new(type, delivery, true, gitRef, GitProviderSupport.BranchOf(gitRef), sha,
            GitProviderSupport.Str(root, "head_commit", "message"), GitProviderSupport.Str(root, "head_commit", "author", "name"),
            deleted || GitProviderSupport.IsZeroSha(sha), ChangedPaths: GitProviderSupport.ChangedPaths(root, limit: 2048));
    }

    /// <summary>
    /// <c>pull_request</c> (ADR 0012): opened, reopened and synchronize (new commits) deploy, closed removes (merged or not); every other action
    /// (labeled, edited, review_requested...) is parsed as <see cref="PullRequestAction.Other"/>. A fork is a pull request whose head repository
    /// is not its base repository; a head repository that is gone (a deleted fork) counts as a fork with no clone URL.
    /// </summary>
    private static WebhookEvent? ParsePullRequest(string type, string delivery, ReadOnlySpan<byte> body)
    {
        using var doc = GitProviderSupport.TryParse(body);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) return null;
        var root = doc.RootElement;
        if (!root.TryGetProperty("pull_request", out var pr) || pr.ValueKind != JsonValueKind.Object) return null;
        var number = GitProviderSupport.Int(pr, "number") ?? GitProviderSupport.Int(root, "number");
        var sha = GitProviderSupport.Str(pr, "head", "sha");
        var source = GitProviderSupport.Str(pr, "head", "ref");
        var target = GitProviderSupport.Str(pr, "base", "ref");
        if (number is not > 0 || sha is null || source is null || target is null) return null;

        var merged = pr.TryGetProperty("merged", out var m) && m.ValueKind == JsonValueKind.True;
        var action = GitProviderSupport.Str(root, "action") switch
        {
            "opened" => PullRequestAction.Opened,
            "reopened" => PullRequestAction.Reopened,
            "synchronize" => PullRequestAction.Updated,
            "closed" => merged ? PullRequestAction.Merged : PullRequestAction.Closed,
            _ => PullRequestAction.Other,
        };
        var headRepo = GitProviderSupport.Str(pr, "head", "repo", "full_name");
        var baseRepo = GitProviderSupport.Str(pr, "base", "repo", "full_name");
        var fromFork = headRepo is null || baseRepo is null || !string.Equals(headRepo, baseRepo, StringComparison.OrdinalIgnoreCase);

        var pullRequest = new PullRequestEvent(action, number.Value, GitProviderSupport.Str(pr, "title"), GitProviderSupport.Str(pr, "user", "login"),
            source, target, sha, GitProviderSupport.Str(pr, "head", "repo", "clone_url") ?? "", fromFork);
        return new(type, delivery, false, null, source, sha, GitProviderSupport.Str(pr, "title"), pullRequest.AuthorLogin, false, pullRequest);
    }
}

/// <summary>GitLab: shared token in <c>X-Gitlab-Token</c>.</summary>
public sealed class GitLabProvider : IGitProvider
{
    public GitProvider Kind => GitProvider.GitLab;

    public bool VerifySignature(IReadOnlyDictionary<string, string> headers, ReadOnlySpan<byte> body, string secret) =>
        GitProviderSupport.Header(headers, "X-Gitlab-Token") is { } token && GitProviderSupport.ConstantTimeEquals(token, secret);

    public WebhookEvent? Parse(IReadOnlyDictionary<string, string> headers, ReadOnlySpan<byte> body)
    {
        var type = GitProviderSupport.Header(headers, "X-Gitlab-Event");
        if (type is null) return null;
        // Older GitLab versions send no delivery id; the body hash makes redeliveries of the same payload idempotent.
        var delivery = GitProviderSupport.Header(headers, "X-Gitlab-Event-UUID")
                       ?? Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        if (type == "Merge Request Hook") return ParseMergeRequest(type, delivery, body);
        if (type != "Push Hook") return new(type, delivery, false, null, null, null, null, null, false);

        using var doc = GitProviderSupport.TryParse(body);
        if (doc is null) return null;
        var root = doc.RootElement;
        var gitRef = GitProviderSupport.Str(root, "ref");
        var sha = GitProviderSupport.Str(root, "checkout_sha") ?? GitProviderSupport.Str(root, "after");
        string? message = null, author = null;
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("commits", out var commits) && commits.ValueKind == JsonValueKind.Array && commits.GetArrayLength() > 0)
        {
            var last = commits[commits.GetArrayLength() - 1];
            message = GitProviderSupport.Str(last, "message");
            author = GitProviderSupport.Str(last, "author", "name");
        }
        var after = GitProviderSupport.Str(root, "after");
        return new(type, delivery, true, gitRef, GitProviderSupport.BranchOf(gitRef), sha, message, author,
            GitProviderSupport.IsZeroSha(after) || GitProviderSupport.IsZeroSha(sha) && sha is not null, ChangedPaths: GitProviderSupport.ChangedPaths(root, limit: 20));
    }

    /// <summary>
    /// <c>Merge Request Hook</c> (ADR 0012): open, reopen, update with new commits (<c>oldrev</c> present: an update of the title or labels
    /// carries none), close and merge. A fork is a merge request whose source project is not its target project.
    /// </summary>
    private static WebhookEvent? ParseMergeRequest(string type, string delivery, ReadOnlySpan<byte> body)
    {
        using var doc = GitProviderSupport.TryParse(body);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) return null;
        var root = doc.RootElement;
        if (!root.TryGetProperty("object_attributes", out var mr) || mr.ValueKind != JsonValueKind.Object) return null;
        var number = GitProviderSupport.Int(mr, "iid");
        var sha = GitProviderSupport.Str(mr, "last_commit", "id");
        var source = GitProviderSupport.Str(mr, "source_branch");
        var target = GitProviderSupport.Str(mr, "target_branch");
        if (number is not > 0 || sha is null || source is null || target is null) return null;

        var action = GitProviderSupport.Str(mr, "action") switch
        {
            "open" => PullRequestAction.Opened,
            "reopen" => PullRequestAction.Reopened,
            "update" when GitProviderSupport.Str(mr, "oldrev") is { Length: > 0 } => PullRequestAction.Updated,
            "close" => PullRequestAction.Closed,
            "merge" => PullRequestAction.Merged,
            _ => PullRequestAction.Other,
        };
        var sourceProject = GitProviderSupport.Long(mr, "source_project_id");
        var targetProject = GitProviderSupport.Long(mr, "target_project_id");
        var fromFork = sourceProject is null || targetProject is null || sourceProject != targetProject;

        var author = GitProviderSupport.Str(root, "user", "username");
        var pullRequest = new PullRequestEvent(action, number.Value, GitProviderSupport.Str(mr, "title"), author, source, target, sha,
            GitProviderSupport.Str(mr, "source", "git_http_url") ?? "", fromFork);
        return new(type, delivery, false, null, source, sha, GitProviderSupport.Str(mr, "title"), author, false, pullRequest);
    }
}

/// <summary>
/// Generic Git hosts: <c>X-Aethera-Token</c> shared token and a small JSON body <c>{"ref":"refs/heads/main","commit":"sha","message":"..."}</c>,
/// so any CI or self-hosted Git server can trigger a deployment.
/// </summary>
public sealed class GenericGitProvider : IGitProvider
{
    public GitProvider Kind => GitProvider.Generic;

    public bool VerifySignature(IReadOnlyDictionary<string, string> headers, ReadOnlySpan<byte> body, string secret) =>
        GitProviderSupport.Header(headers, "X-Aethera-Token") is { } token && GitProviderSupport.ConstantTimeEquals(token, secret);

    public WebhookEvent? Parse(IReadOnlyDictionary<string, string> headers, ReadOnlySpan<byte> body)
    {
        using var doc = GitProviderSupport.TryParse(body);
        if (doc is null) return null;
        var root = doc.RootElement;
        var gitRef = GitProviderSupport.Str(root, "ref");
        var delivery = GitProviderSupport.Header(headers, "X-Aethera-Delivery") ?? Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        return new("push", delivery, gitRef is not null, gitRef, GitProviderSupport.BranchOf(gitRef), GitProviderSupport.Str(root, "commit"),
            GitProviderSupport.Str(root, "message"), GitProviderSupport.Str(root, "author"), false);
    }
}

public static class GitProviders
{
    public static IReadOnlyList<IGitProvider> Defaults { get; } = [new GitHubProvider(), new GitLabProvider(), new GenericGitProvider()];

    public static IGitProvider For(GitProvider kind) => Defaults.First(p => p.Kind == kind);
}

/// <summary>Branch filters of webhook endpoints: exact names, <c>*</c> within one path segment and <c>**</c> across segments.</summary>
public static class BranchMatcher
{
    public static bool Matches(string? filter, string configuredBranch, string branch)
    {
        if (string.IsNullOrWhiteSpace(filter)) return string.Equals(branch, configuredBranch, StringComparison.Ordinal);
        return filter.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Any(p => Glob(p, branch));
    }

    private static bool Glob(string pattern, string input)
    {
        var rx = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace(@"\*\*", "\u0001").Replace(@"\*", "[^/]*").Replace("\u0001", ".*") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(input, rx, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromMilliseconds(100));
    }
}

/// <summary>
/// The watch paths of an application (Coolify's syntax): one glob per line, <c>*</c> within a directory, <c>**</c> across them, a name
/// without wildcards matching the file or everything under it, <c>!</c> excluding. The last pattern that matches a file decides.
/// </summary>
public static class WatchPathMatcher
{
    public static IReadOnlyList<string> Parse(string? patterns) =>
        patterns?.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];

    /// <summary>True when there are no patterns, or one of the changed files is watched.</summary>
    public static bool Matches(IReadOnlyList<string> patterns, IReadOnlyList<string> changedPaths)
    {
        if (patterns.Count == 0) return true;
        var rules = patterns.Select(p => p.StartsWith('!') ? (Watch: false, Regex: ToRegex(p[1..])) : (Watch: true, Regex: ToRegex(p))).ToList();
        var byDefault = rules.All(r => !r.Watch); // only exclusions: everything else is watched
        return changedPaths.Any(path =>
        {
            var watched = byDefault;
            foreach (var (watch, regex) in rules)
                if (regex.IsMatch(path)) watched = watch;
            return watched;
        });
    }

    private static System.Text.RegularExpressions.Regex ToRegex(string pattern)
    {
        var glob = System.Text.RegularExpressions.Regex.Escape(pattern.Trim().TrimStart('/').TrimEnd('/'))
            .Replace(@"\*\*/", "\u0001").Replace(@"\*\*", "\u0002").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]")
            .Replace("\u0001", "(?:.*/)?").Replace("\u0002", ".*");
        return new("^" + glob + "(?:/.*)?$", System.Text.RegularExpressions.RegexOptions.NonBacktracking);
    }
}
