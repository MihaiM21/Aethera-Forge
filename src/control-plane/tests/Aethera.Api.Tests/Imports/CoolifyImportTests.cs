using System.Net;
using System.Text.Json.Nodes;
using Aethera.Api.Tests.Resources;
using Aethera.Domain;
using Aethera.Infrastructure.Imports;
using Aethera.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aethera.Api.Tests.Imports;

/// <summary>A Coolify installation made of canned JSON.</summary>
public sealed class FakeCoolify : ICoolifyApi
{
    public const string Token = "coolify-token-value";

    public Dictionary<string, string> Lists { get; } = [];

    /// <summary>A path that is not here answers 404, as an older Coolify without that part of the API does.</summary>
    public Dictionary<string, string> Objects { get; } = [];

    public Task<JsonObject> ObjectAsync(CoolifySource source, string path, CancellationToken cancellationToken) =>
        Objects.TryGetValue(path, out var json)
            ? Task.FromResult((JsonObject)JsonNode.Parse(json)!)
            : throw new CoolifyException("Coolify answered 404.") { NotFound = true };

    public Task<JsonArray> ListAsync(CoolifySource source, string path, CancellationToken cancellationToken)
    {
        if (source.Token != Token) throw new CoolifyException("Coolify refused the token.");
        return Task.FromResult((JsonArray)JsonNode.Parse(Lists.GetValueOrDefault(path, "[]"))!);
    }
}

public sealed class CoolifyApiFixture : IDisposable
{
    public CoolifyApiFixture()
    {
        Base = new AetheraApiFactory();
        Coolify = new FakeCoolify();
        Factory = Base.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ICoolifyApi>();
            services.AddSingleton<ICoolifyApi>(Coolify);
        }));
        var l = Coolify.Lists;
        l["projects"] = """[{"id":1,"uuid":"p1","name":"Turn One"}]""";
        l["projects/p1/environments"] = """[{"id":10,"name":"production","project_id":1}]""";
        l["applications"] = """
            [
              {"uuid":"web","name":"web","environment_id":10,"build_pack":"nixpacks","git_repository":"acme/web","git_branch":"main",
               "git_commit_sha":"HEAD","base_directory":"/frontend","build_command":"npm run build","start_command":"npm start",
               "ports_exposes":"3000","health_check_enabled":true,"health_check_path":"health","health_check_interval":10,
               "pre_deployment_command":"npm run migrate","watch_paths":"frontend/**\n!**/*.md","limits_memory":"512m","limits_cpus":"0",
               "fqdn":"https://shop.example.test,https://www.shop.example.test/app","custom_docker_run_options":"--cap-add SYS_ADMIN"},
              {"uuid":"cache","name":"cache","environment_id":10,"build_pack":"dockerimage","docker_registry_image_name":"redis",
               "docker_registry_image_tag":"7","ports_exposes":"6379"},
              {"uuid":"pasted","name":"pasted","environment_id":10,"build_pack":"dockerfile","git_repository":"coollabsio/coolify",
               "dockerfile":"FROM alpine"},
              {"uuid":"broken","name":"broken","environment_id":10,"build_pack":"nixpacks","git_repository":"file:///etc"}
            ]
            """;
        l["applications/web/envs"] = """
            [
              {"key":"NODE_ENV","value":"production","is_buildtime":true,"is_runtime":true},
              {"key":"API_TOKEN","value":"s3cr3t-token-value","is_buildtime":false,"is_runtime":true},
              {"key":"DATABASE_URL","value":"postgres://app:hunter2@db:5432/app"},
              {"key":"HIDDEN","is_shown_once":true},
              {"key":"NODE_ENV","value":"preview-only","is_preview":true}
            ]
            """;
        l["services"] = """[{"uuid":"s1","name":"minio","service_type":"minio","environment_id":10}]""";
        l["databases"] = """[{"uuid":"d1","name":"pg","database_type":"standalone-postgresql","environment_id":10}]""";
    }

    public AetheraApiFactory Base { get; }

    public WebApplicationFactory<Program> Factory { get; }

    public FakeCoolify Coolify { get; }

    public async Task<Tenant> NewTenantAsync() => new(Factory, await Factory.SeedIdentityAsync());

    public void Dispose() => Base.Dispose();
}

public sealed class CoolifyClientTests
{
    private const string Token = "coolify-token-value";

    private sealed class Transport(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Sent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent = request;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private static CoolifySource Source => new(CoolifyClient.ApiBaseOf("https://coolify.example.test/panel")!, Token);

    [Fact]
    public async Task It_asks_the_api_with_the_token_as_a_bearer()
    {
        var transport = new Transport(HttpStatusCode.OK, """[{"uuid":"a"}]""");
        using var client = new CoolifyClient(transport);

        var list = await client.ListAsync(Source, "projects/p1/environments", CancellationToken.None);

        Assert.Single(list);
        Assert.Equal("https://coolify.example.test/panel/api/v1/projects/p1/environments", transport.Sent!.RequestUri!.ToString());
        Assert.Equal(("Bearer", Token), (transport.Sent.Headers.Authorization!.Scheme, transport.Sent.Headers.Authorization.Parameter));
        Assert.DoesNotContain(Token, Source.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{}", "refused the token")]
    [InlineData(HttpStatusCode.Redirect, "", "answered 302")]
    [InlineData(HttpStatusCode.OK, "<html></html>", "did not answer with JSON")]
    [InlineData(HttpStatusCode.OK, """{"message":"secret detail"}""", "was not a list")]
    public async Task A_bad_answer_is_explained_without_repeating_it(HttpStatusCode status, string body, string expected)
    {
        using var client = new CoolifyClient(new Transport(status, body));

        var error = await Assert.ThrowsAsync<CoolifyException>(() => client.ListAsync(Source, "projects", CancellationToken.None));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret detail", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_real_transport_refuses_loopback()
    {
        using var client = new CoolifyClient();
        var source = new CoolifySource(new Uri("http://127.0.0.1:1/api/v1/"), Token);

        var error = await Assert.ThrowsAsync<CoolifyException>(() => client.ListAsync(source, "projects", CancellationToken.None));

        Assert.Contains("could not be reached", error.Message, StringComparison.Ordinal);
    }
}

public sealed class CoolifyImportTests(CoolifyApiFixture fixture) : IClassFixture<CoolifyApiFixture>
{
    private const string Base = "/api/v1/imports/coolify";

    private static object Connection => new { url = "http://10.0.0.5:8000", token = FakeCoolify.Token };

    [RequiresDatabaseFact]
    public async Task The_preview_lists_everything_without_handing_out_a_value()
    {
        var tenant = await fixture.NewTenantAsync();

        var response = await tenant.Admin.PostAsync($"{Base}/preview", Connection);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("s3cr3t", text);
        Assert.DoesNotContain("hunter2", text);

        var preview = JsonNode.Parse(text)!;
        var web = preview["applications"]!.AsArray().Single(a => a!["sourceId"]!.GetValue<string>() == "web")!;
        Assert.Equal(("Turn One", "production", "nixpacks", "https://github.com/acme/web"),
            (web["project"]!.GetValue<string>(), web["environment"]!.GetValue<string>(), web["sourceKind"]!.GetValue<string>(), web["repository"]!.GetValue<string>()));
        Assert.Equal((3, 2), (web["variables"]!.GetValue<int>(), web["secrets"]!.GetValue<int>()));
        Assert.Equal("HIDDEN", web["hiddenVariables"]![0]!.GetValue<string>());
        Assert.Contains(web["warnings"]!.AsArray(), w => w!.GetValue<string>().Contains("docker run options", StringComparison.Ordinal));
        Assert.NotNull(preview["applications"]!.AsArray().Single(a => a!["sourceId"]!.GetValue<string>() == "pasted")!["unsupported"]);
        Assert.Equal("minio", preview["services"]![0]!["type"]!.GetValue<string>());
        Assert.Equal("standalone-postgresql", preview["databases"]![0]!["type"]!.GetValue<string>());
    }

    [RequiresDatabaseFact]
    public async Task Chosen_applications_arrive_with_their_settings_and_variables_and_nothing_is_deployed()
    {
        var tenant = await fixture.NewTenantAsync();
        var server = await tenant.CreateServerAsync();
        var request = new { url = "http://10.0.0.5:8000/api/v1", token = FakeCoolify.Token, serverId = server.Id(), applicationIds = new[] { "web", "cache", "pasted", "broken" } };

        var response = await tenant.Admin.PostAsync(Base, request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var results = (await response.ReadAsync())["results"]!.AsArray().ToDictionary(r => r!["sourceId"]!.GetValue<string>(), r => r!);
        Assert.Equal("created", results["web"]["status"]!.GetValue<string>());
        Assert.Equal("created", results["cache"]["status"]!.GetValue<string>());
        Assert.Equal("skipped", results["pasted"]["status"]!.GetValue<string>());
        Assert.Equal("failed", results["broken"]["status"]!.GetValue<string>());
        Assert.Contains("HIDDEN", results["web"]["message"]!.GetValue<string>(), StringComparison.Ordinal);

        var id = Guid.Parse(results["web"]["applicationId"]!.GetValue<string>());
        var app = await (await tenant.Admin.GetAsync($"/api/v1/applications/{id}")).ReadAsync();
        Assert.False(app["gitSource"]!["autoDeploy"]!.GetValue<bool>());
        Assert.Equal("frontend", app["build"]!["context"]!.GetValue<string>());
        Assert.Equal("npm run migrate", app["deploy"]!["preDeployCommand"]!.GetValue<string>());
        Assert.Equal(["frontend/**", "!**/*.md"], app["deploy"]!["watchPaths"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal(3000, app["runtime"]!["ports"]![0]!["containerPort"]!.GetValue<int>());
        Assert.Equal("/health", app["runtime"]!["healthCheck"]!["path"]!.GetValue<string>());
        Assert.Equal(512L * 1024 * 1024, app["runtime"]!["resources"]!["memoryLimitBytes"]!.GetValue<long>());

        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
        var variables = await db.EnvironmentVariables.AsNoTracking().Where(v => v.WorkloadId == id).ToDictionaryAsync(v => v.Key);
        Assert.Equal(["API_TOKEN", "DATABASE_URL", "NODE_ENV"], variables.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(("production", true), (variables["NODE_ENV"].Value, variables["NODE_ENV"].IsBuildTime));
        Assert.Null(variables["API_TOKEN"].Value);
        Assert.NotNull(variables["API_TOKEN"].SecretId);
        Assert.NotNull(variables["DATABASE_URL"].SecretId);
        Assert.False(await db.Deployments.AnyAsync(d => d.WorkloadId == id));
        // Without includeDomains the application keeps only an automatic domain at most; Coolify's names stay where they are.
        Assert.False(await db.Domains.AnyAsync(d => d.WorkloadId == id && d.Hostname == "shop.example.test"));

        var audit = await tenant.AuditAsync(action: "import.coolify");
        Assert.DoesNotContain(audit, e => e.MetadataJson.Contains(FakeCoolify.Token, StringComparison.Ordinal));

        var again = await (await tenant.Admin.PostAsync(Base, new { request.url, request.token, request.serverId, applicationIds = new[] { "web" } })).ReadAsync();
        Assert.Equal("skipped", again["results"]![0]!["status"]!.GetValue<string>());
    }

    [RequiresDatabaseFact]
    public async Task Domains_come_along_only_when_asked_for()
    {
        var tenant = await fixture.NewTenantAsync();
        var server = await tenant.CreateServerAsync();

        var response = await (await tenant.Admin.PostAsync(Base,
            new { url = "http://10.0.0.5:8000", token = FakeCoolify.Token, serverId = server.Id(), applicationIds = new[] { "web" }, includeDomains = true })).ReadAsync();
        var id = Guid.Parse(response["results"]![0]!["applicationId"]!.GetValue<string>());

        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
        var domains = await db.Domains.AsNoTracking().Where(d => d.WorkloadId == id).OrderBy(d => d.Hostname).ToListAsync();
        Assert.Equal([("shop.example.test", "/", true), ("www.shop.example.test", "/app", false)], domains.Select(d => (d.Hostname, d.PathPrefix, d.IsPrimary)));
    }

    [RequiresDatabaseFact]
    public async Task Only_administrators_and_a_wrong_token_changes_nothing()
    {
        var tenant = await fixture.NewTenantAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await tenant.Developer.PostAsync($"{Base}/preview", Connection)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tenant.Token(OrganizationRole.Admin, "read", "write").PostAsync($"{Base}/preview", Connection)).StatusCode);

        var refused = await tenant.Admin.PostAsync($"{Base}/preview", new { url = "http://10.0.0.5:8000", token = "wrong" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Contains("refused the token", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var invalid = await tenant.Admin.PostAsync($"{Base}/preview", new { url = "file:///etc/passwd", token = "a b" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
    }

    [Theory]
    [InlineData("https://coolify.example.com", "https://coolify.example.com/api/v1/")]
    [InlineData("http://10.0.0.5:8000/api/v1/", "http://10.0.0.5:8000/api/v1/")]
    [InlineData("https://host.example/coolify", "https://host.example/coolify/api/v1/")]
    [InlineData("ftp://host.example", null)]
    [InlineData("https://user:pass@host.example", null)]
    [InlineData("https://host.example/?a=1", null)]
    public void The_api_root_follows_from_the_panel_address(string url, string? expected) =>
        Assert.Equal(expected, CoolifyClient.ApiBaseOf(url)?.ToString());

    [Theory]
    [InlineData("10.0.0.5", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("203.0.113.9", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("fe80::1", false)]
    public void Metadata_and_loopback_addresses_are_never_called(string address, bool allowed) =>
        Assert.Equal(allowed, CoolifyClient.IsAllowedTarget(IPAddress.Parse(address)));
}
