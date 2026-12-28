using System.Net;
using System.Text.Json.Nodes;
using Aethera.Api.Features.Imports;
using Aethera.Api.Tests.Resources;
using Aethera.Domain;
using Aethera.Engine.Deployments;
using Aethera.Infrastructure.Deployments;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aethera.Api.Tests.Imports;

/// <summary>The databases, one-click services and scheduled tasks of a Coolify 4.7 installation, as its API answers with a <c>read:sensitive</c> token.</summary>
public sealed class CoolifyResourcesFixture : IDisposable
{
    public const string GrafanaCompose = """
        services:
          grafana:
            image: grafana/grafana-oss
            container_name: grafana
            exclude_from_hc: true
            environment:
              - SERVICE_URL_GRAFANA_3000
              - GF_SECURITY_ADMIN_PASSWORD=${SERVICE_PASSWORD_GRAFANA}
            volumes:
              - grafana-data:/var/lib/grafana
              - type: bind
                source: ./grafana.ini
                target: /etc/grafana/grafana.ini
                content: |
                  [server]
            ports:
              - "3300:3000"
            labels:
              - traefik.enable=true
              - com.example.team=ops
        """;

    public CoolifyResourcesFixture()
    {
        Inner = new CoolifyApiFixture();
        var l = Inner.Coolify.Lists;
        l["databases"] = """
            [
              {"uuid":"pguuid","name":"turnone-db","database_type":"standalone-postgresql","environment_id":10,"image":"postgres:17-alpine",
               "postgres_user":"t1","postgres_password":"pg-pass-value","postgres_db":"turnone","is_public":true,"public_port":5432,"limits_memory":"512m",
               "backup_configs":[{"enabled":true,"frequency":"daily"}]},
              {"uuid":"mongouuid","name":"cache-db","database_type":"standalone-mongodb","environment_id":10,"image":"mongo:7",
               "mongo_initdb_root_username":"root","mongo_initdb_root_password":"mongo-pass-value","mongo_conf":"storage: {}","is_public":false},
              {"uuid":"redisuuid","name":"redis","database_type":"standalone-redis","environment_id":10,"image":"redis:7.2","enable_ssl":true},
              {"uuid":"keydbuuid","name":"keydb","database_type":"standalone-keydb","environment_id":10,"image":"eqalpha/keydb"},
              {"uuid":"maskeduuid","name":"masked","database_type":"standalone-postgresql","environment_id":10,"image":"postgres:16","postgres_user":"t1"}
            ]
            """;
        l["databases/redisuuid/envs"] = """[{"key":"REDIS_PASSWORD","value":"redis-pass-value"},{"key":"REDIS_USERNAME","value":"default"}]""";
        l["services"] = """[{"uuid":"grafuuid","name":"grafana","service_type":"grafana","environment_id":10,"docker_compose_raw":COMPOSE},{"uuid":"blind","name":"blind","service_type":"minio","environment_id":10}]"""
            .Replace("COMPOSE", JsonValue.Create(GrafanaCompose).ToJsonString(), StringComparison.Ordinal);
        l["services/grafuuid/envs"] = """[{"key":"SERVICE_PASSWORD_GRAFANA","value":"graf-pass-value"},{"key":"SERVICE_URL_GRAFANA","value":"https://grafana.example.test"}]""";
        l["services/grafuuid/applications"] = """[{"uuid":"x","name":"grafana","fqdn":"https://grafana.example.test"}]""";
        l["services/grafuuid/scheduled-tasks"] = """[{"name":"report","command":"grafana cli admin stats","frequency":"daily","container":"grafana","timeout":600,"enabled":true}]""";
        l["applications"] = """
            [
              {"uuid":"api","name":"api","environment_id":10,"build_pack":"dockerimage","docker_registry_image_name":"acme/api","docker_registry_image_tag":"1",
               "ports_exposes":"5000","ports_mappings":"5001:5000","fqdn":"https://api.example.test:5000"},
              {"uuid":"stack","name":"stack","environment_id":10,"build_pack":"dockercompose","git_repository":"acme/stack","git_branch":"main",
               "docker_compose_raw":"services:\n  client:\n    build: .\n    ports: ['127.0.0.1:3000:3000']\n  api:\n    build: ./api\n"}
            ]
            """;
        l["applications/api/scheduled-tasks"] = """
            [
              {"name":"sync","command":"node sync.js","frequency":"*/5 * * * *","timeout":300,"enabled":true},
              {"name":"sync","command":"node other.js","frequency":"@hourly","enabled":true},
              {"name":"odd","command":"true","frequency":"whenever","enabled":true}
            ]
            """;
        l["applications/stack/scheduled-tasks"] = """[{"name":"which","command":"true","frequency":"daily"}]""";
        var o = Inner.Coolify.Objects;
        o["databases/pguuid/storages"] = """{"persistent_storages":[{"name":"postgres-data-pguuid","mount_path":"/var/lib/postgresql/data","host_path":null}],"file_storages":[]}""";
        o["databases/mongouuid/storages"] = """
            {"persistent_storages":[{"name":"mongodb-configdb-mongouuid","mount_path":"/data/configdb"},{"name":"mongodb-db-mongouuid","mount_path":"/data/db"}],"file_storages":[]}
            """;
        o["services/grafuuid/storages"] = """{"persistent_storages":[{"name":"grafuuid_grafana-data","mount_path":"/var/lib/grafana"}],"file_storages":[]}""";
        o["applications/api/storages"] = """
            {"persistent_storages":[{"name":"api-uploads","mount_path":"/app/uploads"},{"name":"api-host","mount_path":"/app/host","host_path":"/srv/data"}],
             "file_storages":[{"mount_path":"/app/config.json","fs_path":"/data/coolify/x"}]}
            """;
    }

    public CoolifyApiFixture Inner { get; }

    public void Dispose() => Inner.Dispose();
}

public sealed class CoolifyResourceImportTests(CoolifyResourcesFixture fixture) : IClassFixture<CoolifyResourcesFixture>
{
    private const string Base = "/api/v1/imports/coolify";

    private static object Body(string serverId, string[]? applications = null, string[]? databases = null, string[]? services = null, bool domains = false, bool ports = false) => new
    {
        url = "http://10.0.0.5:8000", token = FakeCoolify.Token, serverId, applicationIds = applications, databaseIds = databases, serviceIds = services,
        includeDomains = domains, includePublishedPorts = ports,
    };

    private static async Task<Dictionary<string, JsonNode>> ImportAsync(Tenant tenant, object body)
    {
        var response = await tenant.Admin.PostAsync(Base, body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.ReadAsync())["results"]!.AsArray().ToDictionary(r => r!["sourceId"]!.GetValue<string>(), r => r!);
    }

    private static string Text(JsonNode node, string property) => node[property]!.GetValue<string>();

    private static string Warnings(JsonNode node) => string.Join('\n', node["warnings"]!.AsArray().Select(w => w!.GetValue<string>()));

    [RequiresDatabaseFact]
    public async Task The_preview_says_what_each_database_and_service_becomes_without_a_password()
    {
        var tenant = await fixture.Inner.NewTenantAsync();
        var response = await tenant.Admin.PostAsync($"{Base}/preview", new { url = "http://10.0.0.5:8000", token = FakeCoolify.Token });
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("pass-value", text);

        var preview = JsonNode.Parse(text)!;
        var databases = preview["databases"]!.AsArray().ToDictionary(d => Text(d!, "sourceId"), d => d!);
        var pg = databases["pguuid"];
        Assert.Equal(("postgres", "postgres:17-alpine", 5432), (Text(pg, "templateKey"), Text(pg, "image"), pg["publicPort"]!.GetValue<int>()));
        Assert.Contains("opens it to the internet on port 5432", Warnings(pg));
        Assert.Contains("backup policy", Warnings(pg));
        Assert.Equal(["/data/configdb", "/data/db"], databases["mongouuid"]["volumes"]!.AsArray().Select(v => v!.GetValue<string>()));
        Assert.Contains("custom configuration", Warnings(databases["mongouuid"]));
        Assert.Contains("TLS", Warnings(databases["redisuuid"]));
        Assert.Equal(["/data"], databases["redisuuid"]["volumes"]!.AsArray().Select(v => v!.GetValue<string>())); // storages not listed: the usual path
        Assert.Contains("no template", Text(databases["keydbuuid"], "unsupported"));
        Assert.Contains("read:sensitive", Text(databases["maskeduuid"], "unsupported"));

        var services = preview["services"]!.AsArray().ToDictionary(d => Text(d!, "sourceId"), d => d!);
        Assert.Equal(1, services["grafuuid"]["scheduledTasks"]!.GetValue<int>());
        Assert.Equal("3300:3000", services["grafuuid"]["publishedPorts"]![0]!.GetValue<string>());
        Assert.Contains("read:sensitive", Text(services["blind"], "unsupported"));

        var stack = preview["applications"]!.AsArray().Single(a => Text(a!, "sourceId") == "stack")!;
        Assert.Contains("Published ports left out (127.0.0.1:3000:3000)", Warnings(stack));
        Assert.Contains("not clear which service", Warnings(stack));
    }

    [RequiresDatabaseFact]
    public async Task A_database_arrives_with_its_image_credentials_and_former_name_and_empty_volumes()
    {
        var tenant = await fixture.Inner.NewTenantAsync();
        var server = await tenant.CreateServerAsync();
        var results = await ImportAsync(tenant, Body(server.Id().ToString(), databases: ["pguuid", "mongouuid", "redisuuid", "keydbuuid", "maskeduuid"]));
        Assert.Equal(["created", "created", "created", "skipped", "skipped"],
            new[] { "pguuid", "mongouuid", "redisuuid", "keydbuuid", "maskeduuid" }.Select(k => Text(results[k], "status")));
        Assert.Equal("database", Text(results["pguuid"], "kind"));
        Assert.Contains("Do not deploy it before its data is moved", Text(results["pguuid"], "message"));

        await using var scope = fixture.Inner.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
        async Task<Service> Load(string id)
        {
            var key = Guid.Parse(Text(results[id], "serviceId"));
            return await db.Services.AsNoTracking().Include(s => s.EnvironmentVariables).Include(s => s.Volumes).Include(s => s.Ports).SingleAsync(s => s.Id == key);
        }

        var pg = await Load("pguuid");
        Assert.Equal(("postgres", "postgres:17-alpine", 512L << 20), (pg.TemplateKey, pg.Image, pg.Runtime.MemoryLimitBytes));
        Assert.Equal(["POSTGRES_DB", "POSTGRES_PASSWORD", "POSTGRES_USER"], pg.EnvironmentVariables.Select(e => e.Key).Order(StringComparer.Ordinal));
        Assert.Equal("t1", pg.EnvironmentVariables.Single(e => e.Key == "POSTGRES_USER").Value);
        Assert.NotNull(pg.EnvironmentVariables.Single(e => e.Key == "POSTGRES_PASSWORD").SecretId);
        Assert.Null(pg.EnvironmentVariables.Single(e => e.Key == "POSTGRES_PASSWORD").Value);
        Assert.All(pg.Ports, p => Assert.Null(p.PublishedPort));
        var volume = Assert.Single(pg.Volumes);
        Assert.Equal("/var/lib/postgresql/data", volume.MountPath);
        Assert.Equal(VolumeNameKind.Own, VolumeNames.Classify(volume.Name, pg.Slug, pg.Id));
        Assert.EndsWith("-data", volume.Name);

        // The host name applications still have in their connection strings.
        Assert.Equal("pguuid", DeploymentSnapshotFactory.Create(pg).FormerName);

        // Redis takes the password through the template's command, so it must be there under the template's name.
        var redis = await Load("redisuuid");
        Assert.NotNull(redis.EnvironmentVariables.Single(e => e.Key == "REDIS_PASSWORD").SecretId);
        Assert.Contains("requirepass", redis.ConfigJson);

        Assert.False(await db.Deployments.AnyAsync(d => d.WorkloadId == pg.Id));
        var reveal = await (await tenant.Admin.GetAsync($"/api/v1/services/{pg.Id}/env")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("pg-pass-value", reveal);

        var again = await ImportAsync(tenant, Body(server.Id().ToString(), databases: ["pguuid"]));
        Assert.Equal("skipped", Text(again["pguuid"], "status"));
        Assert.Contains("Already imported", Text(again["pguuid"], "message"));
        var preview = await (await tenant.Admin.PostAsync($"{Base}/preview", new { url = "http://10.0.0.5:8000", token = FakeCoolify.Token })).ReadAsync();
        Assert.Equal(pg.Id, Guid.Parse(Text(preview["databases"]!.AsArray().Single(d => Text(d!, "sourceId") == "pguuid")!, "importedId")));
    }

    [RequiresDatabaseFact]
    public async Task A_one_click_service_becomes_a_compose_application_with_its_variables_domain_and_tasks()
    {
        var tenant = await fixture.Inner.NewTenantAsync();
        var server = await tenant.CreateServerAsync();
        var result = (await ImportAsync(tenant, Body(server.Id().ToString(), services: ["grafuuid"], domains: true)))["grafuuid"];
        Assert.Equal(("created", "service"), (Text(result, "status"), Text(result, "kind")));
        Assert.Contains("Published ports left out (3300:3000)", Warnings(result));

        var id = Guid.Parse(Text(result, "applicationId"));
        await using var scope = fixture.Inner.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
        var app = await db.Applications.AsNoTracking().Include(a => a.ComposeSource).Include(a => a.EnvironmentVariables).Include(a => a.Domains).SingleAsync(a => a.Id == id);
        Assert.Equal((ApplicationSourceKind.Compose, "coolify", "grafuuid"), (app.SourceKind, app.ImportedFrom, app.ImportedId));
        // The file keeps its ports, so they can be published once Coolify has let go of them.
        Assert.Contains("3300:3000", app.ComposeSource!.InlineContent);
        Assert.False(app.ComposeSource.PublishPorts);
        Assert.NotNull(app.EnvironmentVariables.Single(e => e.Key == "SERVICE_PASSWORD_GRAFANA").SecretId);
        var domain = Assert.Single(app.Domains);
        Assert.Equal(("grafana.example.test", "grafana", 3000), (domain.Hostname, domain.ComposeService, domain.TargetPort));
        var task = await db.ScheduledTasks.AsNoTracking().SingleAsync(t => t.WorkloadId == id);
        Assert.Equal(("report", "grafana", "0 0 * * *", 600, false, null), (task.Name, task.ComposeService, task.Schedule, task.TimeoutSeconds, task.Enabled, task.NextRunAt));
    }

    [RequiresDatabaseFact]
    public async Task An_application_brings_volumes_and_tasks_and_publishes_ports_only_when_asked()
    {
        var tenant = await fixture.Inner.NewTenantAsync();
        var server = await tenant.CreateServerAsync();
        var result = (await ImportAsync(tenant, Body(server.Id().ToString(), applications: ["api"], domains: true)))["api"];
        Assert.Equal("created", Text(result, "status"));
        var warnings = Warnings(result);
        Assert.Contains("5001:5000", warnings);
        Assert.Contains("/srv/data", warnings);
        Assert.Contains("/app/config.json", warnings);
        Assert.Contains("'odd' was left out", warnings);

        var id = Guid.Parse(Text(result, "applicationId"));
        await using var scope = fixture.Inner.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
        Assert.Equal(["/app/uploads"], await db.Volumes.Where(v => v.WorkloadId == id).Select(v => v.MountPath).ToListAsync());
        Assert.Null((await db.WorkloadPorts.SingleAsync(p => p.WorkloadId == id)).PublishedPort);
        Assert.Equal(5000, (await db.Domains.SingleAsync(d => d.WorkloadId == id)).TargetPort);
        var tasks = await db.ScheduledTasks.AsNoTracking().Where(t => t.WorkloadId == id).OrderBy(t => t.Name).ToListAsync();
        Assert.Equal([("sync", "*/5 * * * *"), ("sync 2", "0 * * * *")], tasks.Select(t => (t.Name, t.Schedule)));
        Assert.All(tasks, t => Assert.False(t.Enabled));

        var other = await fixture.Inner.NewTenantAsync();
        var elsewhere = await other.CreateServerAsync();
        var published = (await ImportAsync(other, Body(elsewhere.Id().ToString(), applications: ["api"], ports: true)))["api"];
        var publishedId = Guid.Parse(Text(published, "applicationId"));
        Assert.Equal(5001, (await db.WorkloadPorts.SingleAsync(p => p.WorkloadId == publishedId)).PublishedPort);
    }

    [RequiresDatabaseFact]
    public async Task Something_must_be_chosen()
    {
        var tenant = await fixture.Inner.NewTenantAsync();
        var server = await tenant.CreateServerAsync();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await tenant.Admin.PostAsync(Base, Body(server.Id().ToString()))).StatusCode);
    }
}

public sealed class CoolifyComposeFileTests
{
    [Fact]
    public void Only_what_means_something_to_Coolify_is_removed()
    {
        var result = CoolifyComposeFile.Convert(CoolifyResourcesFixture.GrafanaCompose, keepPorts: false);

        foreach (var gone in new[] { "container_name", "exclude_from_hc", "traefik", "content", "3300", "grafana.ini" }) Assert.DoesNotContain(gone, result.Content);
        foreach (var kept in new[] { "grafana/grafana-oss", "SERVICE_URL_GRAFANA_3000", "${SERVICE_PASSWORD_GRAFANA}", "grafana-data:/var/lib/grafana", "com.example.team=ops" })
            Assert.Contains(kept, result.Content);
        Assert.Equal(["grafana"], result.Services);
        Assert.Equal(["grafana/grafana-oss"], result.Images);
        Assert.Equal(["3300:3000"], result.PublishedPorts);
        Assert.Contains("/etc/grafana/grafana.ini", Assert.Single(result.Warnings));
        // What it writes is a compose file again, and converting twice changes nothing.
        Assert.Equal(result.Content, CoolifyComposeFile.Convert(result.Content, keepPorts: false).Content);
    }

    [Fact]
    public void Volumes_and_networks_that_Coolify_declares_by_itself_are_declared()
    {
        const string file = """
            services:
              app:
                image: a
                volumes: ["data:/data", "app/logs:/logs:ro", "/anonymous", "./local:/local", "known:/known", {type: volume, source: long, target: /long}]
                networks: [inner]
              db:
                image: b
                networks: {inner: {}, default: {}}
            volumes:
              known: {driver: local}
            """;
        var root = new YamlDotNet.Serialization.DeserializerBuilder().Build()
            .Deserialize<Dictionary<string, Dictionary<string, object>>>(CoolifyComposeFile.Convert(file, keepPorts: false).Content);
        Assert.Equal(["app-logs", "data", "known", "long"], root["volumes"].Keys.Order(StringComparer.Ordinal));
        Assert.Contains("app-logs:/logs:ro", CoolifyComposeFile.Convert(file, keepPorts: false).Content);
        Assert.Equal("local", ((Dictionary<object, object>)root["volumes"]["known"])["driver"]);
        Assert.Equal(["inner"], root["networks"].Keys);
        Assert.DoesNotContain("volumes", CoolifyComposeFile.Convert("services:\n  a:\n    image: x\n", keepPorts: false).Content);
    }

    [Fact]
    public void Ports_stay_when_asked_and_strings_that_look_like_numbers_stay_strings()
    {
        const string file = "services:\n  db:\n    image: influxdb:2.7\n    environment:\n      ENABLED: \"true\"\n      ZIP: \"0123\"\n    ports:\n      - \"8087:8086\"\n      - \"9999\"\n";
        var result = CoolifyComposeFile.Convert(file, keepPorts: true);
        Assert.Equal(["8087:8086"], result.PublishedPorts);
        Assert.Contains("\"8087:8086\"", result.Content);
        Assert.Contains("\"true\"", result.Content);
        Assert.Contains("\"0123\"", result.Content);
    }
}
