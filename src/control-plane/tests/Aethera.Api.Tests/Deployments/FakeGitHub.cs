using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Aethera.Api.Tests.Deployments;

/// <summary>The handful of api.github.com calls a GitHub App makes, answered from memory.</summary>
public sealed class FakeGitHub : HttpMessageHandler
{
    public const string WebhookSecret = "app-hook-secret";
    public const string Token = "ghs_installation_token";

    private static readonly Lazy<string> PrivateKey = new(() => RSA.Create(2048).ExportRSAPrivateKeyPem());

    /// <summary>Every call: method, path, bearer and body.</summary>
    public List<(string Method, string Path, string? Bearer, string? Body)> Calls { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Calls) Calls.Add((request.Method.Method, path, request.Headers.Authorization?.Parameter, body));
        object? answer = path switch
        {
            _ when path.StartsWith("/app-manifests/", StringComparison.Ordinal) =>
                new { id = 42, slug = "aethera-test", pem = PrivateKey.Value, webhook_secret = WebhookSecret, owner = new { login = "acme" } },
            "/app/installations" => new[] { new { id = 7, account = new { login = "acme" } } },
            "/app/installations/7/access_tokens" => new { token = Token },
            "/installation/repositories" => new
            {
                repositories = new[] { new { full_name = "acme/api", clone_url = "https://github.com/acme/api.git", default_branch = "main", @private = true } },
            },
            _ => null,
        };
        return new HttpResponseMessage(answer is null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json"),
        };
    }
}
