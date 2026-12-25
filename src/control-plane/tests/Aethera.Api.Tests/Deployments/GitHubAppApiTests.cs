using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aethera.Api.Tests.Agents;
using Aethera.Api.Tests.Resources;
using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Infrastructure.Persistence;
using Aethera.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aethera.Api.Tests.Deployments;

[Collection(DeploymentsApiCollection.Name)]
public sealed class GitHubAppApiTests(DeploymentsFixture fixture)
{
    private const string Base = "/api/v1/git-credentials";

    private async Task<string> ConnectAsync(Tenant t)
    {
        var start = await (await t.Admin.PostAsync($"{Base}/github-app/manifest", Json.Body(new { }))).ReadAsync();
        var created = await t.Admin.PostAsync($"{Base}/github-app", Json.Body(new { code = "abc123", state = start["state"]!.GetValue<string>() }));
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var text = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain("PRIVATE KEY", text);
        Assert.DoesNotContain(FakeGitHub.WebhookSecret, text);
        return (await created.ReadAsync()).Id();
    }

    private static async Task<(HttpStatusCode Status, string Body)> DeliverAsync(
        HttpClient client, string credentialId, string eventName, object payload, string secret = FakeGitHub.WebhookSecret)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/webhooks/github-app/{credentialId}") { Content = new ByteArrayContent(bytes) };
        request.Headers.Add("X-GitHub-Event", eventName);
        request.Headers.Add("X-GitHub-Delivery", Guid.NewGuid().ToString());
        request.Headers.Add("X-Hub-Signature-256", "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), bytes)));
        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static object Push(string repository) => new
    {
        @ref = "refs/heads/main", after = "6dcb09b5b57875f334f61aebed695e2e4193db5e", repository = new { full_name = repository },
        head_commit = new { message = "change", author = new { name = "Dev" } },
    };

    [RequiresDatabaseFact]
    public async Task The_manifest_points_GitHub_back_to_this_instance_and_its_state_cannot_be_reused_by_someone_else()
    {
        var t = await fixture.NewTenantAsync();
        var start = await (await t.Admin.PostAsync($"{Base}/github-app/manifest", Json.Body(new { organization = "acme" }))).ReadAsync();
        Assert.StartsWith("https://github.com/organizations/acme/settings/apps/new?state=", start["url"]!.GetValue<string>());
        var manifest = JsonDocument.Parse(start["manifest"]!.GetValue<string>()).RootElement;
        Assert.StartsWith("https://aethera.test/webhooks/github-app/", manifest.GetProperty("hook_attributes").GetProperty("url").GetString());
        Assert.False(manifest.GetProperty("public").GetBoolean());

        var other = await fixture.NewTenantAsync();
        var stolen = await other.Admin.PostAsync($"{Base}/github-app", Json.Body(new { code = "abc", state = start["state"]!.GetValue<string>() }));
        Assert.Contains(("/state", "invalid"), await stolen.ValidationErrorsAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await t.Developer.PostAsync($"{Base}/github-app/manifest", Json.Body(new { }))).StatusCode);
    }

    [RequiresDatabaseFact]
    public async Task A_push_to_the_apps_webhook_deploys_the_applications_that_use_it_with_a_one_repository_token()
    {
        fixture.Transport.Commands.Clear();
        fixture.Transport
            .On<BuildImageCommand, BuildOutcome>(c => new BuildOutcome(c.Spec.BuildId, "sha256:img", "sha256:dig", c.Spec.ImageTags, [], 1, TimeSpan.Zero, "dockerfile",
                "6dcb09b5b57875f334f61aebed695e2e4193db5e", false, "linux/amd64", false))
            .On<ContainerCreateCommand, ContainerCreated>(c => new ContainerCreated("cid-gh", c.Spec.Name, ContainerRunState.Running, []))
            .On<ContainerRemoveCommand, Unit>(_ => Unit.Value)
            .On<ImageRemoveCommand, Unit>(_ => Unit.Value)
            .On<ImageInspectCommand, DockerImage>(c => new DockerImage("sha256:img", [c.Image], [], 1, null, new Dictionary<string, string>(), "amd64", "linux", 0))
            .On<HealthProbeCommand, HealthProbeOutcome>(_ => new HealthProbeOutcome(true, 1, 0, TimeSpan.Zero, "running", null))
            .On<NetworkCreateCommand, DockerNetwork>(c => new DockerNetwork("n", c.NetworkName, "bridge", "local", false, true, false, [], new Dictionary<string, string>(), null, []));
        var t = await fixture.NewTenantAsync();
        var credential = await ConnectAsync(t);
        var anonymous = fixture.Factory.CreateClient();

        // Installing the app tells Aethera where it is installed.
        var installed = await DeliverAsync(anonymous, credential, "installation", new { action = "created", installation = new { id = 7, account = new { login = "acme" } } });
        Assert.Equal(HttpStatusCode.OK, installed.Status);
        Assert.Equal("acme", (await t.Viewer.GetJsonAsync($"{Base}/{credential}"))["gitHubApp"]!["account"]!.GetValue<string>());
        var repositories = await t.Developer.GetJsonAsync($"{Base}/{credential}/repositories");
        Assert.Equal("acme/api", repositories["items"]![0]!["fullName"]!.GetValue<string>());

        var server = await t.CreateServerAsync();
        var (_, env) = await t.CreateProjectWithEnvironmentAsync();
        var app = await t.Developer.CreateAsync("/api/v1/applications", new
        {
            name = Tenant.Unique("gh"), environmentId = env, serverId = server.Id(), sourceKind = "git",
            gitSource = new { repositoryUrl = "https://github.com/acme/api.git", branch = "main", gitCredentialId = credential, autoDeploy = true },
            build = new { engine = "dockerfile", context = ".", dockerfilePath = "Dockerfile" },
        });

        var forged = await DeliverAsync(anonymous, credential, "push", Push("acme/api"), secret: "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, forged.Status);
        var elsewhere = await DeliverAsync(anonymous, credential, "push", Push("acme/other"));
        Assert.Contains("No application", elsewhere.Body);
        var push = await DeliverAsync(anonymous, credential, "push", Push("acme/api"));
        Assert.True(push.Status == HttpStatusCode.Accepted, push.Body);

        Deployment? deployment = null;
        await GatewayFixture.EventuallyAsync(async () =>
        {
            await using var scope = fixture.Factory.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
            var applicationId = Guid.Parse(app.Id());
            deployment = await db.Deployments.AsNoTracking().FirstOrDefaultAsync(d => d.WorkloadId == applicationId);
            return deployment?.Status is DeploymentStatus.Running or DeploymentStatus.Failed;
        }, "the pushed deployment", timeoutMs: 15000);
        Assert.True(deployment!.Status == DeploymentStatus.Running, deployment.FailureReason);

        var build = fixture.Transport.Commands.Select(c => c.Command).OfType<BuildImageCommand>().Single();
        Assert.Equal(FakeGitHub.Token, build.Spec.Git!.Credentials!.HttpsToken!.Value);
        Assert.Equal("x-access-token", build.Spec.Git.Credentials.HttpsUsername);
        var request = fixture.GitHub.Calls.Last(c => c.Path.EndsWith("/access_tokens", StringComparison.Ordinal) && c.Body!.Contains("contents"));
        Assert.Contains("\"repositories\":[\"api\"]", request.Body);
        Assert.Contains("\"contents\":\"read\"", request.Body);
        Assert.Equal(3, request.Bearer!.Split('.').Length); // the app authenticates with a JWT, not with a stored token

        // Uninstalling forgets the installation.
        await DeliverAsync(anonymous, credential, "installation", new { action = "deleted", installation = new { id = 7 } });
        Assert.Null((await t.Viewer.GetJsonAsync($"{Base}/{credential}"))["gitHubApp"]!["installationId"]);
    }
}
