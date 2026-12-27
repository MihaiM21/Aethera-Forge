using System.Net;
using System.Text.Json.Nodes;
using Aethera.Api.Tests.Agents;
using Aethera.Api.Tests.Resources;
using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Engine.Deployments;
using Aethera.Infrastructure.Handover;
using Aethera.Infrastructure.Jobs;
using Aethera.Infrastructure.Persistence;
using Aethera.Testing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aethera.Api.Tests.Imports;

/// <summary>Containers as Coolify 4.7.13 with Caddy runs them.</summary>
internal static class CoolifyServer
{
    public const string Id = "aka1examplestack00000001";

    public static DockerContainer Container(
        string name, Dictionary<string, string>? labels = null, string image = "app:1", ContainerRunState state = ContainerRunState.Running,
        IReadOnlyList<VolumeMountSpec>? mounts = null, params string[] networks) => new(
        "id-" + name, "/" + name, image, "sha", state, "", ContainerHealthState.None, null, null, null, 0, false, 0, labels ?? [], [], mounts ?? [],
        (networks.Length == 0 ? ["coolify"] : networks).Select((n, i) => new ContainerNetworkInfo(n, $"10.0.{i}.9", "", [])).ToList(), null);

    public static DockerContainer Proxy(string image = "lucaslorentz/caddy-docker-proxy:2.8-alpine") =>
        Container("coolify-proxy", image: image, networks: ["coolify", Id]) with
        {
            Ports = [new(80, 80), new(443, 443), new(443, 443, null, PortProtocolKind.Udp)],
        };

    /// <summary>The labels of <c>fqdnLabelsForCaddy</c>.</summary>
    public static Dictionary<string, string> Site(string address, int? port = 3000, string path = "/", string id = Id, string pullRequest = "0") => new()
    {
        ["coolify.managed"] = "true", ["coolify.applicationUuid"] = id, ["coolify.pullRequestId"] = pullRequest,
        ["caddy_ingress_network"] = "coolify", ["caddy_0"] = address, ["caddy_0.header"] = "-Server", ["caddy_0.try_files"] = "{path} /index.html /index.php",
        ["caddy_0.handle_path.0_reverse_proxy"] = port is null ? "{{upstreams}}" : $"{{{{upstreams {port}}}}}",
        ["caddy_0.handle_path.0_reverse_proxy.stream_close_delay"] = "24h", ["caddy_0.handle_path"] = path + "*", ["caddy_0.encode"] = "zstd gzip",
        ["traefik.enable"] = "true",
    };
}

public sealed class HandoverPlannerTests
{
    private static Application App(ApplicationSourceKind kind = ApplicationSourceKind.Git) => new()
    {
        Name = "Hub", Slug = "hub", SourceKind = kind, EnvironmentId = Guid.NewGuid(), ImportedFrom = "coolify", ImportedId = CoolifyServer.Id,
    };

    [Fact]
    public void The_bridge_describes_the_same_site_and_the_guard_only_adds_the_check()
    {
        var app = App();
        var old = CoolifyServer.Container($"{CoolifyServer.Id}-134249", CoolifyServer.Site("http://hub.example.com, https://hub.example.com"));
        var plan = HandoverPlanner.Build(app, [old, CoolifyServer.Proxy()], deployed: true);

        Assert.Empty(plan.Blockers);
        Assert.Null(plan.DataBlocker);
        Assert.Equal(HandoverState.Coolify, plan.State);
        var pair = Assert.Single(plan.Pairs);
        Assert.Equal(("hub", 3000), (pair.Target, Assert.Single(pair.Ports)));
        Assert.Equal(new HandoverSite("https", "hub.example.com", "/"), Assert.Single(pair.Sites));

        const string proxy = "caddy_0.handle_path.0_reverse_proxy";
        foreach (var (key, value) in old.Labels.Where(l => l.Key.StartsWith("caddy", StringComparison.Ordinal))) Assert.Equal(value, pair.BridgeLabels[key]);
        Assert.Equal(("10s", "60s"), (pair.BridgeLabels[proxy + ".lb_try_duration"], pair.BridgeLabels[proxy + ".fail_duration"]));
        Assert.DoesNotContain(pair.BridgeLabels.Keys, k => k.StartsWith("traefik.", StringComparison.Ordinal) || k.StartsWith("coolify.", StringComparison.Ordinal));
        Assert.Equal(
            ["caddy_0", "caddy_0.handle_path", proxy, proxy + ".health_interval", proxy + ".health_port", proxy + ".health_timeout", proxy + ".health_uri"],
            pair.GuardLabels.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(("http://hub.example.com, https://hub.example.com", "/*", ""), (pair.GuardLabels["caddy_0"], pair.GuardLabels["caddy_0.handle_path"], pair.GuardLabels[proxy]));

        var bridge = HandoverPlanner.BridgeSpec(app, pair, [pair.Former.Name], "agent:1");
        Assert.Equal(["bridge", "--target", "hub", "--ports", "3000", "--health-port", "47193"], bridge.Command);
        Assert.Equal(["coolify", DeploymentPlanBuilder.EnvironmentNetwork(app.EnvironmentId)], bridge.Networks!.Select(n => n.Network));
        Assert.Equal(pair.Former.Name, bridge.Labels![HandoverPlanner.FormerLabel]);
        Assert.False(bridge.Labels.ContainsKey("aethera.workload")); // not a container of the application: no terminal, no teardown by accident
        Assert.Null(bridge.Ports);

        // On the way back the check is one that only Coolify's copy passes: its own port, its own answer.
        var leave = HandoverPlanner.LeaveSpec(app, pair, new Dictionary<HandoverRoute, int> { [pair.Routes[0]] = 302 }, "agent:1").Labels!;
        Assert.Equal(("3000", "302", "/", "hub.example.com"),
            (leave[proxy + ".health_port"], leave[proxy + ".health_status"], leave[proxy + ".health_uri"], leave[proxy + ".health_headers.Host"]));
        Assert.Equal(("http://hub.example.com, https://hub.example.com", "/*", ""), (leave["caddy_0"], leave["caddy_0.handle_path"], leave[proxy]));
    }

    [Fact]
    public void Every_routed_service_of_a_compose_application_gets_its_own_and_the_others_are_only_stopped()
    {
        var app = App(ApplicationSourceKind.Compose);
        DockerContainer Service(string name, Dictionary<string, string> labels) => CoolifyServer.Container($"{name}-{CoolifyServer.Id}-133249", labels, networks: [CoolifyServer.Id]);
        var plain = new Dictionary<string, string> { ["coolify.managed"] = "true", ["coolify.applicationUuid"] = CoolifyServer.Id };
        var plan = HandoverPlanner.Build(app,
            [Service("client", CoolifyServer.Site("https://hub.example.com")), Service("api", CoolifyServer.Site("https://hub.example.com", 5271, "/api")), Service("worker", plain), CoolifyServer.Proxy()], true);

        Assert.Equal([("api", "hub-api", 5271), ("client", "hub-client", 3000)], plan.Pairs.Select(p => (p.Former.Service!, p.Target, p.Ports[0])));
        Assert.Equal("/api", plan.Pairs[0].Sites[0].Path);
        Assert.Equal(["api", "client", "worker"], plan.Former.Select(f => f.Service));
        Assert.Equal(4, plan.Pairs.SelectMany(p => new[] { p.BridgeName, p.GuardName }).Distinct().Count());
        Assert.Equal([CoolifyServer.Id], plan.Pairs[0].Networks);
    }

    [Fact]
    public void Other_applications_and_pull_requests_are_left_alone()
    {
        var plan = HandoverPlanner.Build(App(),
        [
            CoolifyServer.Proxy(),
            CoolifyServer.Container("other", CoolifyServer.Site("https://other.example.com", id: "zga1exampleother00000001")),
            CoolifyServer.Container($"{CoolifyServer.Id}-pr-7", CoolifyServer.Site("https://pr.example.com", pullRequest: "7")),
            CoolifyServer.Container($"hub-{CoolifyServer.Id}", new() { ["aethera.managed"] = "true" }),
        ], true);
        Assert.Empty(plan.Former);
        Assert.Contains(plan.Blockers, b => b.Contains("no container", StringComparison.Ordinal));
    }

    [Fact]
    public void What_is_in_the_way_is_said()
    {
        var old = CoolifyServer.Container($"{CoolifyServer.Id}-1", CoolifyServer.Site("https://a.example.com", null),
            mounts: [new(MountKind.Volume, "uploads", "/app/uploads"), new(MountKind.Bind, "/etc/x", "/x", true)]);

        var traefik = HandoverPlanner.Build(App(), [old, CoolifyServer.Proxy("traefik:v3.6")], true);
        Assert.Contains(traefik.Blockers, b => b.Contains("not Caddy", StringComparison.Ordinal));
        Assert.Contains(HandoverPlanner.Build(App(), [old], true).Blockers, b => b.Contains("does not run", StringComparison.Ordinal));

        var plan = HandoverPlanner.Build(App(), [old, CoolifyServer.Proxy()], deployed: false);
        Assert.Contains(plan.Blockers, b => b.StartsWith("Deploy the application", StringComparison.Ordinal));
        Assert.Contains("/app/uploads", plan.DataBlocker);
        Assert.DoesNotContain("/x", plan.DataBlocker);
        Assert.Equal([80], plan.Pairs[0].Ports); // {{upstreams}} without a port is Caddy's default

        var unrouted = CoolifyServer.Container($"{CoolifyServer.Id}-1", new() { ["coolify.managed"] = "true" });
        Assert.Contains(HandoverPlanner.Build(App(), [unrouted, CoolifyServer.Proxy()], true).Blockers, b => b.Contains("no visitors", StringComparison.Ordinal));
    }

    [Fact]
    public void The_state_is_read_from_the_server()
    {
        var app = App();
        DockerContainer Helper(string role, ContainerRunState state = ContainerRunState.Running) =>
            CoolifyServer.Container("aethera-" + role, new() { ["aethera.managed"] = "true", ["aethera.role"] = role, [HandoverPlanner.WorkloadLabel] = app.Id.ToString() }, state: state);
        var old = CoolifyServer.Container($"{CoolifyServer.Id}-1", CoolifyServer.Site("https://a.example.com"), state: ContainerRunState.Exited);

        var moved = HandoverPlanner.Build(app, [old, CoolifyServer.Proxy(), Helper("bridge"), Helper("guard")], true);
        Assert.Equal((HandoverState.Aethera, 0, 0), (moved.State, moved.Warnings.Count, moved.Blockers.Count));
        Assert.Equal(HandoverState.Unfinished, HandoverPlanner.Build(app, [old, CoolifyServer.Proxy(), Helper("bridge")], true).State);
        Assert.Equal(HandoverState.Unfinished, HandoverPlanner.Build(app, [old, CoolifyServer.Proxy(), Helper("leave")], true).State);

        var again = HandoverPlanner.Build(app, [old with { State = ContainerRunState.Running }, CoolifyServer.Proxy(), Helper("bridge"), Helper("guard")], true);
        Assert.Contains("started its copy again", Assert.Single(again.Warnings));
    }

    [Fact]
    public void Only_what_the_variables_name_is_connected_and_never_next_to_its_replacement()
    {
        const string db = "nca1exampledatabase00001";
        var managed = new Dictionary<string, string> { ["coolify.managed"] = "true" };
        IReadOnlyList<DockerContainer> containers =
        [
            CoolifyServer.Container(db, managed), CoolifyServer.Container(db + "-proxy", managed), CoolifyServer.Container("influxdb-kya1exampleinflux0000001", managed),
            CoolifyServer.Container("vca1exampleunused0000001", managed), CoolifyServer.Container("p8a1examplestopped000001", managed, state: ContainerRunState.Exited),
        ];
        string[] values = [$"postgres://u:p@{db}:5432/app", "http://influxdb-kya1exampleinflux0000001:8086", "xvca1exampleunused0000001x", "mongodb://p8a1examplestopped000001"];

        Assert.Equal(["influxdb-kya1exampleinflux0000001", db], FormerNeighbours.ToAttach(containers, values, [], "env"));
        Assert.Equal([db], FormerNeighbours.ToAttach(containers, values, ["kya1exampleinflux0000001"], "env"));
        Assert.Equal(["influxdb-kya1exampleinflux0000001"], FormerNeighbours.ToAttach(containers, values, [db], "env"));
        Assert.Empty(FormerNeighbours.ToAttach(containers, values, [], "coolify")); // already there
    }
}

public sealed class HandoverFixture : IDisposable
{
    public HandoverFixture()
    {
        Base = new AetheraApiFactory();
        Factory = Jobs.JobsApiFixture.Configure(Base, _ => { }).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IServerTransport>();
            services.AddSingleton<IServerTransport>(Transport);
            var handler = services.Single(d => d.ServiceType == typeof(IJobHandler) && d.ImplementationType == typeof(HandoverJobHandler));
            services.Remove(handler);
            services.AddSingleton<IJobHandler>(new HandoverJobHandler { Settle = TimeSpan.Zero, ArrivalTimeout = TimeSpan.FromSeconds(1) });
        }));
    }

    public AetheraApiFactory Base { get; }
    public WebApplicationFactory<Program> Factory { get; }
    public FakeServerTransport Transport { get; } = new();

    public void Dispose() => Base.Dispose();
}

/// <summary>The job against a server whose Docker is played by a dictionary: what matters is the order of the steps.</summary>
public sealed class HandoverApiTests(HandoverFixture fixture) : IClassFixture<HandoverFixture>
{
    private readonly Dictionary<string, DockerContainer> _docker = [];
    private readonly List<string> _steps = [];
    private Func<HttpProbeTarget, int> _site = _ => 200;
    private bool _served = true;
    private int _here = 200;

    private static readonly string Old = $"{CoolifyServer.Id}-134249";

    private void Play(IReadOnlyList<VolumeMountSpec>? mounts = null)
    {
        foreach (var c in new[] { CoolifyServer.Proxy(), CoolifyServer.Container(Old, CoolifyServer.Site("https://hub.example.com"), mounts: mounts) }) _docker[c.Name.TrimStart('/')] = c;
        DockerContainer Set(string name, ContainerRunState state, string verb)
        {
            _steps.Add($"{verb} {name.Split('-')[0]}{(name.StartsWith("aethera", StringComparison.Ordinal) ? "-" + name.Split('-')[1] : "")}");
            return _docker[name] = _docker[name] with { State = state };
        }

        fixture.Transport.Commands.Clear();
        fixture.Transport
            .On<ContainerListCommand, IReadOnlyList<DockerContainer>>(_ => _docker.Values.ToList())
            .On<ContainerInspectCommand, DockerContainer>(c => _docker[c.Container])
            .On<ContainerCreateCommand, ContainerCreated>(c =>
            {
                _docker[c.Spec.Name] = CoolifyServer.Container(c.Spec.Name, new Dictionary<string, string>(c.Spec.Labels!), c.Spec.Image);
                _steps.Add("create aethera-" + c.Spec.Name.Split('-')[1]);
                return new ContainerCreated("x", c.Spec.Name, ContainerRunState.Running, []);
            })
            .On<ContainerStopCommand, DockerContainer>(c => Set(c.Container, ContainerRunState.Exited, "stop"))
            .On<ContainerStartCommand, DockerContainer>(c => Set(c.Container, ContainerRunState.Running, "start"))
            .On<ContainerRemoveCommand, Unit>(c => { _steps.Add("remove aethera-" + c.Container.Split('-')[1]); _docker.Remove(c.Container); return Unit.Value; })
            .On<HealthProbeCommand, HealthProbeOutcome>(c =>
            {
                var status = c.Target switch
                {
                    HttpProbeTarget { Url: var url } when url.EndsWith("/served", StringComparison.Ordinal) => _served ? 200 : 503,
                    HttpProbeTarget { Url: var url } when url == "http://10.0.0.9:3000/" => _here,
                    HttpProbeTarget http => _site(http),
                    _ => 200,
                };
                return new HealthProbeOutcome(status is >= 200 and < 400, 1, status, TimeSpan.Zero, "", null);
            });
    }

    private async Task<(Tenant Tenant, string Path)> AppAsync(bool deployed = true, bool imported = true)
    {
        var tenant = new Tenant(fixture.Factory, await fixture.Factory.SeedIdentityAsync());
        var server = await tenant.CreateServerAsync();
        var (_, environment) = await tenant.CreateProjectWithEnvironmentAsync();
        var app = await tenant.Admin.CreateAsync("/api/v1/applications", new { name = "Hub", environmentId = environment, serverId = server.Id(), sourceKind = "dockerImage", image = new { image = "acme/hub" } });
        var id = Guid.Parse(app.Id());
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
        var row = await db.Workloads.SingleAsync(w => w.Id == id);
        if (imported) (row.ImportedFrom, row.ImportedId) = ("coolify", CoolifyServer.Id);
        if (deployed)
        {
            var deployment = Deployment.Queue(row.Id, row.EnvironmentId, row.ServerId, row.AllocateDeploymentNumber(), DeploymentTrigger.Manual, DateTimeOffset.UtcNow, "recreate");
            db.Deployments.Add(deployment);
            await db.SaveChangesAsync();
            row.CurrentDeploymentId = deployment.Id;
        }
        await db.SaveChangesAsync();
        if (deployed)
            _docker["hub-1"] = CoolifyServer.Container("hub-1", new() { ["aethera.managed"] = "true", ["aethera.workload"] = id.ToString() }, networks: DeploymentPlanBuilder.EnvironmentNetwork(row.EnvironmentId));
        return (tenant, $"/api/v1/applications/{id}/handover");
    }

    private async Task<Job> RunAsync(Tenant tenant, string path, object? body = null)
    {
        var response = await tenant.Admin.PostAsync(path, body ?? new { });
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = Guid.Parse((await response.ReadAsync()).Id());
        Job? job = null;
        await GatewayFixture.EventuallyAsync(async () =>
        {
            await using var scope = fixture.Factory.Services.CreateAsyncScope();
            job = await scope.ServiceProvider.GetRequiredService<AetheraDbContext>().Jobs.AsNoTracking().SingleAsync(j => j.Id == id);
            return job.Status is JobStatus.Succeeded or JobStatus.Failed;
        }, "the handover to finish", timeoutMs: 20000);
        return job!;
    }

    private static string ErrorOf(Job job) => JsonNode.Parse(job.ErrorJson!)!["code"]!.GetValue<string>();

    private static string State(JsonNode node) => node["state"]!.GetValue<string>();

    [RequiresDatabaseFact]
    public async Task A_switch_stops_the_old_copy_last_and_the_way_back_starts_it_first()
    {
        Play();
        var (tenant, path) = await AppAsync();
        var before = await tenant.Admin.GetJsonAsync(path);
        Assert.Equal(("coolify", true), (State(before), before["canSwitch"]!.GetValue<bool>()));
        Assert.Equal("https://hub.example.com", before["sites"]![0]!.GetValue<string>());

        var job = await RunAsync(tenant, path + "/switch");
        Assert.Equal(JobStatus.Succeeded, job.Status);
        Assert.Equal(["create aethera-bridge", "create aethera-guard", $"stop {CoolifyServer.Id}"], _steps);
        Assert.Equal("aethera", State(await tenant.Admin.GetJsonAsync(path)));
        // The site is asked for by name on the proxy's own ports, as a visitor would.
        var visit = fixture.Transport.Received<HealthProbeCommand>().Select(c => c.Target).OfType<HttpProbeTarget>().First(t => !t.Url.EndsWith("/served", StringComparison.Ordinal));
        Assert.Equal(("https://127.0.0.1:443/", "hub.example.com", true), (visit.Url, visit.Headers!["Host"], visit.InsecureSkipVerify));
        await (await tenant.Admin.PostAsync(path + "/switch", new { })).AssertProblemAsync(409, "handover.already_switched");

        _steps.Clear();
        Assert.Equal(JobStatus.Succeeded, (await RunAsync(tenant, path + "/revert")).Status);
        Assert.Equal([$"start {CoolifyServer.Id}", "remove aethera-guard", "create aethera-leave", "stop aethera-bridge", "remove aethera-bridge", "remove aethera-leave"], _steps);
        Assert.Equal("coolify", State(await tenant.Admin.GetJsonAsync(path)));
        Assert.Single(await tenant.AuditAsync(action: "application.handover_switch_requested"));
        Assert.Single(await tenant.AuditAsync(action: "application.handover_revert_requested"));
    }

    [RequiresDatabaseFact]
    public async Task A_site_that_fails_from_here_goes_back_and_the_old_copy_was_never_touched()
    {
        Play();
        _site = _ => _docker.Keys.Any(k => k.StartsWith("aethera-guard", StringComparison.Ordinal)) ? 502 : 200;
        var (tenant, path) = await AppAsync();
        var job = await RunAsync(tenant, path + "/switch");
        Assert.Equal((JobStatus.Failed, "handover.site_fails"), (job.Status, ErrorOf(job)));
        Assert.Equal(["create aethera-bridge", "create aethera-guard", "remove aethera-guard", "create aethera-leave", "stop aethera-bridge", "remove aethera-bridge", "remove aethera-leave"], _steps);
        Assert.Equal(ContainerRunState.Running, _docker[Old].State);
    }

    [RequiresDatabaseFact]
    public async Task An_application_that_does_not_answer_here_never_gets_a_visitor()
    {
        Play();
        _here = 0;
        var (tenant, path) = await AppAsync();
        var job = await RunAsync(tenant, path + "/switch");
        Assert.Equal((JobStatus.Failed, "handover.site_fails"), (job.Status, ErrorOf(job)));
        Assert.Empty(_steps);

        _docker.Remove("hub-1"); // stopped, or never started
        Assert.Equal("handover.not_running", ErrorOf(await RunAsync(tenant, path + "/switch")));
        Assert.Empty(_steps);
    }

    [RequiresDatabaseFact]
    public async Task Nothing_is_taken_out_of_rotation_before_a_visitor_arrived()
    {
        Play();
        _served = false;
        var (tenant, path) = await AppAsync();
        var job = await RunAsync(tenant, path + "/switch");
        Assert.Equal((JobStatus.Failed, "handover.no_visitors"), (job.Status, ErrorOf(job)));
        Assert.Equal(["create aethera-bridge", "create aethera-leave", "stop aethera-bridge", "remove aethera-bridge", "remove aethera-leave"], _steps);
    }

    [RequiresDatabaseFact]
    public async Task Data_in_Coolify_needs_a_decision_and_the_rest_is_refused()
    {
        Play([new VolumeMountSpec(MountKind.Volume, "uploads", "/app/uploads")]);
        var (tenant, path) = await AppAsync();
        await (await tenant.Admin.PostAsync(path + "/switch", new { })).AssertProblemAsync(409, "handover.data");
        Assert.Empty(_steps);
        Assert.Equal(JobStatus.Succeeded, (await RunAsync(tenant, path + "/switch", new { leaveData = true })).Status);
        Assert.Equal(HttpStatusCode.OK, (await tenant.Viewer.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tenant.Developer.PostAsync(path + "/switch", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await tenant.Developer.PostAsync(path + "/revert", new { })).StatusCode);

        var (other, notDeployed) = await AppAsync(deployed: false);
        await (await other.Admin.PostAsync(notDeployed + "/switch", new { })).AssertProblemAsync(409, "handover.blocked");
        var (third, own) = await AppAsync(imported: false);
        await (await third.Admin.GetAsync(own)).AssertProblemAsync(409, "handover.not_imported");
    }
}
