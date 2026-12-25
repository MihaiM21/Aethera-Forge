using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aethera.Domain;

namespace Aethera.Infrastructure.GitHub;

/// <summary>GitHub refused or could not be reached. The message is safe to show: it never contains a key or a token.</summary>
public sealed class GitHubApiException(string message, bool retryable = false, Exception? inner = null) : Exception(message, inner)
{
    public bool Retryable { get; } = retryable;
}

/// <summary>What GitHub returns once for an app created from a manifest.</summary>
public sealed record GitHubAppRegistration(long Id, string Slug, string? Owner, string PrivateKey, string WebhookSecret);

public sealed record GitHubInstallation(long Id, string Account);

public sealed record GitHubRepository(string FullName, string CloneUrl, string DefaultBranch, bool Private);

/// <summary>
/// The few calls a GitHub App needs, against github.com only: create it from a manifest, find its installation, mint short-lived installation
/// tokens and list the repositories the installation may read.
/// </summary>
public partial class GitHubAppClient(HttpClient http, IClock clock)
{
    public const string ApiBase = "https://api.github.com";
    private const int MaxRepositoryPages = 10;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,200}$")]
    private static partial Regex ManifestCode();

    public async Task<GitHubAppRegistration> ConvertManifestAsync(string code, CancellationToken ct)
    {
        if (!ManifestCode().IsMatch(code)) throw new GitHubApiException("The code from GitHub is not valid.");
        using var response = await SendAsync(HttpMethod.Post, $"/app-manifests/{code}/conversions", bearer: null, body: null, ct);
        var root = await ReadAsync(response, ct);
        return new GitHubAppRegistration(
            root.GetProperty("id").GetInt64(), Text(root, "slug"),
            root.TryGetProperty("owner", out var owner) && owner.ValueKind == JsonValueKind.Object ? Text(owner, "login") : null,
            Text(root, "pem"), Text(root, "webhook_secret"));
    }

    /// <summary>The installations of the app. A private app has at most one: the account that owns it.</summary>
    public async Task<IReadOnlyList<GitHubInstallation>> ListInstallationsAsync(long appId, string privateKey, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, "/app/installations?per_page=30", Jwt(appId, privateKey, clock.UtcNow), null, ct);
        var root = await ReadAsync(response, ct);
        return root.EnumerateArray()
            .Select(i => new GitHubInstallation(i.GetProperty("id").GetInt64(), i.TryGetProperty("account", out var a) ? Text(a, "login") : ""))
            .ToList();
    }

    /// <summary>A token of one hour, limited to <paramref name="repository"/> (its name without the owner) and to <paramref name="permissions"/>.</summary>
    public async Task<string> CreateTokenAsync(
        long appId, string privateKey, long installationId, string? repository, IReadOnlyDictionary<string, string>? permissions, CancellationToken ct)
    {
        var body = new Dictionary<string, object>();
        if (repository is not null) body["repositories"] = new[] { repository };
        if (permissions is not null) body["permissions"] = permissions;
        using var response = await SendAsync(HttpMethod.Post, $"/app/installations/{installationId}/access_tokens", Jwt(appId, privateKey, clock.UtcNow),
            JsonSerializer.Serialize(body), ct);
        return Text(await ReadAsync(response, ct), "token");
    }

    public async Task<IReadOnlyList<GitHubRepository>> ListRepositoriesAsync(string token, CancellationToken ct)
    {
        var repositories = new List<GitHubRepository>();
        for (var page = 1; page <= MaxRepositoryPages; page++)
        {
            using var response = await SendAsync(HttpMethod.Get, $"/installation/repositories?per_page=100&page={page}", token, null, ct);
            var items = (await ReadAsync(response, ct)).GetProperty("repositories");
            repositories.AddRange(items.EnumerateArray().Select(r => new GitHubRepository(
                Text(r, "full_name"), Text(r, "clone_url"), Text(r, "default_branch"), r.TryGetProperty("private", out var p) && p.ValueKind == JsonValueKind.True)));
            if (items.GetArrayLength() < 100) break;
        }

        return repositories;
    }

    /// <summary>The app's own credential: a JWT signed with its private key, valid for nine minutes.</summary>
    public static string Jwt(long appId, string privateKey, DateTimeOffset now)
    {
        static string Encode(byte[] value) => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        var header = Encode(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }, Json));
        // A minute in the past for clock drift, as GitHub recommends.
        var claims = Encode(JsonSerializer.SerializeToUtf8Bytes(
            new { iat = now.ToUnixTimeSeconds() - 60, exp = now.ToUnixTimeSeconds() + 540, iss = appId.ToString(System.Globalization.CultureInfo.InvariantCulture) }, Json));
        using var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(privateKey);
            var signature = rsa.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return $"{header}.{claims}.{Encode(signature)}";
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            throw new GitHubApiException("The private key of the GitHub App cannot be read.", inner: ex);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? bearer, string? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, ApiBase + path);
        request.Headers.UserAgent.ParseAdd("Aethera");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new GitHubApiException("GitHub could not be reached.", retryable: true, ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new GitHubApiException("GitHub did not answer in time.", retryable: true, ex);
        }

        if (response.IsSuccessStatusCode) return response;
        var status = response.StatusCode;
        response.Dispose();
        throw new GitHubApiException(status switch
        {
            HttpStatusCode.Unauthorized => "GitHub rejected the app's key. Was the app deleted or its key replaced?",
            HttpStatusCode.NotFound => "GitHub does not know this app or installation.",
            HttpStatusCode.UnprocessableEntity => "GitHub refused the request: is the app installed on this repository, with the permissions it needs?",
            _ => $"GitHub answered {(int)status}.",
        }, retryable: status is HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new GitHubApiException("GitHub sent an answer that cannot be read.", retryable: true, ex);
        }
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw new GitHubApiException($"GitHub's answer has no '{name}'.");
}
