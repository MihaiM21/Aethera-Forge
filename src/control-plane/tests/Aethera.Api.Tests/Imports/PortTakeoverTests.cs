using System.Net;
using System.Text.Json.Nodes;
using Aethera.Api.Tests.Agents;
using Aethera.Api.Tests.Resources;
using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Infrastructure.Handover;
using Aethera.Infrastructure.Persistence;
using Aethera.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aethera.Api.Tests.Imports;

public sealed class PortTakeoverPlannerTests
{
    private const string Other = "zga1exampleother00000001";
    private static readonly DateTimeOffset Until = new(2027, 3, 1, 0, 0, 0, TimeSpan.Zero);

    private static Application App(ApplicationSourceKind kind = ApplicationSourceKind.Git, string id = CoolifyServer.Id, string slug = "hub") => new()
    {
        Name = slug, Slug = slug, SourceKind = kind, EnvironmentId = Guid.NewGuid(), ImportedFrom = "coolify", ImportedId = id,
    };

    private static DockerContainer Bridge(Workload w, Dictionary<string, string> site, string? service = null, string role = "bridge") => CoolifyServer.Container(
        $"aethera-{role}-{w.Slug}-{service}-{site.GetHashCode()}",
        new(site.Where(l => l.Key.StartsWith("caddy", StringComparison.Ordinal)))
        {
            ["aethera.managed"] = "true", ["aethera.role"] = role, [HandoverPlanner.WorkloadLabel] = w.Id.ToString(), [HandoverPlanner.ServiceLabel] = service ?? "",
        });

    private static PortTakeoverPlan Build(IReadOnlyList<DockerContainer> containers, IReadOnlyList<Workload> workloads, (Workload W, string Host, string Path)[]? served = null, bool acme = true,
        IReadOnlyList<ProxyCertificateInfo>? certificates = null, bool oldAgent = false) =>
        PortTakeoverPlanner.Build([CoolifyServer.Proxy(), .. containers], workloads,
            (served ?? []).GroupBy(s => s.W.Id).ToDictionary(g => g.Key, g => (IReadOnlySet<(string, string)>)g.Select(s => (s.Host, s.Path)).ToHashSet()),
            oldAgent ? null : certificates ?? [new(["hub.example.com"], "CN=R11", Until)], acme);

    [Fact]
    public void Every_address_of_a_moved_application_is_ready_or_can_be_added()
    {
        var hub = App(ApplicationSourceKind.Compose);
        var client = CoolifyServer.Site("http://hub.example.com, https://hub.example.com");
        var api = CoolifyServer.Site("https://hub.example.com", 5271, "/api");
        // The guard repeats the site: it must not appear twice, nor hide what the bridge says.
        var plan = Build([Bridge(hub, client, "client"), Bridge(hub, client, "client", "guard"), Bridge(hub, api, "api")], [hub], [(hub, "hub.example.com", "/")]);

        Assert.Equal(PortHolder.Coolify, plan.Holder);
        Assert.Empty(plan.Blockers);
        Assert.Equal([("/", SiteReadiness.Ready), ("/api", SiteReadiness.Prepare)], plan.Sites.Select(s => (s.Path, s.Readiness)));
        Assert.All(plan.Sites, s => Assert.Equal((hub.Id, true, Until), (s.Workload!.Id, s.Https, s.CertificateUntil!.Value)));
        // Coolify writes handle_path: the application does not see /api.
        Assert.Equal(new SiteRoute("api", 5271, true, null), plan.Sites[1].Route);
        Assert.Equal(new SiteRoute("client", 3000, false, null), plan.Sites[0].Route);
    }

    [Fact]
    public void What_still_runs_in_Coolify_would_stop_working()
    {
        var moved = App();
        var there = App(id: Other, slug: "shop");
        var plan = Build(
        [
            Bridge(moved, CoolifyServer.Site("https://hub.example.com")),
            CoolifyServer.Container(CoolifyServer.Id + "-99", CoolifyServer.Site("https://hub.example.com")), // Coolify started it again: the bridge decides
            CoolifyServer.Container(Other + "-1", CoolifyServer.Site("https://shop.example.com", id: Other)),
            CoolifyServer.Container("unknownunknownunknown-1", CoolifyServer.Site("http://plain.example.com", id: "unknownunknownunknown")),
        ], [moved, there], [(moved, "hub.example.com", "/")]);
        Assert.Equal([("hub.example.com", SiteReadiness.Ready), ("plain.example.com", SiteReadiness.Coolify), ("shop.example.com", SiteReadiness.Coolify)],
            plan.Sites.Select(s => (s.Host, s.Readiness)));
        Assert.Contains("not in Aethera", plan.Sites[1].Reason);
        Assert.False(plan.Sites[1].Https);
        Assert.Contains("switch it to Aethera first", plan.Sites[2].Reason);
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public void An_empty_copy_here_never_gets_the_visitors_of_the_one_with_the_data()
    {
        var app = App();
        var old = CoolifyServer.Container(CoolifyServer.Id + "-1", CoolifyServer.Site("https://hub.example.com"), mounts: [new(MountKind.Volume, "uploads", "/uploads")]);
        (Workload, string, string)[] served = [(app, "hub.example.com", "/")];
        var site = Assert.Single(Build([old], [app], served).Sites);
        Assert.Equal(SiteReadiness.Coolify, site.Readiness);
        Assert.Contains("data", site.Reason);

        // Without data the copy here is as good, and the other one goes on running for nothing.
        var plan = Build([old with { Mounts = [] }], [app], served);
        Assert.Equal(SiteReadiness.Ready, Assert.Single(plan.Sites).Readiness);
        Assert.Contains("still runs in Coolify too", Assert.Single(plan.Warnings));
    }

    [Fact]
    public void Redirects_wildcards_and_missing_certificates_are_told_apart()
    {
        var app = App();
        var www = CoolifyServer.Site("https://www.example.com");
        www["caddy_0.redir"] = "https://hub.example.com{uri}";
        var plan = Build([Bridge(app, www), Bridge(app, CoolifyServer.Site("https://*.apps.example.com"))], [app], certificates: [new(["coolify.example.com"], "", Until)]);
        Assert.Equal([("*.apps.example.com", SiteReadiness.Coolify), ("www.example.com", SiteReadiness.Prepare)], plan.Sites.Select(s => (s.Host, s.Readiness)));
        Assert.Equal("hub.example.com", plan.Sites[1].Route!.RedirectTo);
        Assert.Contains(plan.Warnings, w => w.Contains("no certificate for www.example.com", StringComparison.Ordinal));
        Assert.Contains(plan.Warnings, w => w.Contains("certificates for coolify.example.com", StringComparison.Ordinal));

        // A wildcard certificate covers a name below it.
        Assert.Equal(Until, Assert.Single(Build([Bridge(app, CoolifyServer.Site("https://a.example.com"))], [app], certificates: [new(["*.example.com"], "", Until)]).Sites).CertificateUntil);
    }

    [Fact]
    public void What_is_in_the_way_and_who_has_the_ports()
    {
        var app = App();
        var bridge = Bridge(app, CoolifyServer.Site("https://hub.example.com"));
        Assert.Contains("email", Assert.Single(Build([bridge], [app], acme: false).Blockers));
        Assert.Contains("too old", Assert.Single(Build([bridge], [app], oldAgent: true).Blockers));

        IReadOnlyDictionary<Guid, IReadOnlySet<(string, string)>> none = new Dictionary<Guid, IReadOnlySet<(string, string)>>();
        Assert.Equal(PortHolder.None, PortTakeoverPlanner.Build([bridge], [app], none, [], true).Holder);
        Assert.Contains("not Caddy", Assert.Single(PortTakeoverPlanner.Build([CoolifyServer.Proxy("traefik:v3.6")], [], none, [], true).Blockers));
        var own = CoolifyServer.Container("aethera-traefik") with { Ports = [new(80, 80), new(443, 443)] };
        var stopped = CoolifyServer.Proxy() with { State = ContainerRunState.Exited };
        Assert.Equal((PortHolder.Aethera, 0), (PortTakeoverPlanner.Build([stopped, own, bridge], [app], none, null, false) is var plan ? plan.Holder : default, plan.Blockers.Count));
        Assert.Equal(PortHolder.Coolify, PortTakeoverPlanner.Build([CoolifyServer.Proxy(), own with { Ports = [new(80, 18080)] }], [], none, [], true).Holder);

        // From then on an application cannot go back by itself, and one that never moved needs its domain, not a bridge.
        var former = CoolifyServer.Container(CoolifyServer.Id + "-1", CoolifyServer.Site("https://hub.example.com"), state: ContainerRunState.Exited);
        Assert.Contains("ports 80 and 443", HandoverPlanner.Build(app, [stopped, own, former, bridge], true).RevertBlocker);
        Assert.Contains("give the application its domain", Assert.Single(HandoverPlanner.Build(app, [stopped, own, former], true).Blockers));
        Assert.Null(HandoverPlanner.Build(app, [CoolifyServer.Proxy(), former, bridge], true).RevertBlocker);
    }
}

public sealed class PortTakeoverApiTests(HandoverFixture fixture) : IClassFixture<HandoverFixture>
{
    private readonly List<DockerContainer> _docker = [CoolifyServer.Proxy(), CoolifyServer.Container("aethera-traefik") with { Ports = [new(80, 18080), new(443, 18443)] }];

    private void Play()
    {
        fixture.Transport.Commands.Clear();
        fixture.Transport
            .On<ContainerListCommand, IReadOnlyList<DockerContainer>>(_ => _docker.ToList())
            .On<ProxyCertificatesCommand, IReadOnlyList<ProxyCertificateInfo>>([new(["hub.example.com"], "CN=R11", DateTimeOffset.UtcNow.AddDays(50))])
            .On<ProxyEnsureCommand, ProxyEnsured>(c =>
            {
                if (c.Takeover is { } takeover)
                {
                    _docker[0] = _docker[0] with { State = takeover.GiveBack ? ContainerRunState.Running : ContainerRunState.Exited };
                    _docker[1] = _docker[1] with { Ports = [new(80, c.HttpPort), new(443, c.HttpsPort)] };
                }
                return new ProxyEnsured("traefik", "proxy-1", "v3.6", true, true, "abc") { CertificatesImported = c.Takeover is { GiveBack: false } ? ["hub.example.com"] : [] };
            })
            .On<ImagePullCommand, ImagePulled>(_ => new ImagePulled("sha256:img", "sha256:dig", 1, [], false))
            .On<ImageInspectCommand, DockerImage>(c => new DockerImage("sha256:img", [c.Image], [], 1, null, new Dictionary<string, string>(), "amd64", "linux", 0))
            .On<ImageRemoveCommand, Unit>(_ => Unit.Value)
            .On<NetworkCreateCommand, DockerNetwork>(c => new DockerNetwork("n", c.NetworkName, "bridge", "local", false, true, false, [], new Dictionary<string, string>(), null, []))
            .On<ContainerCreateCommand, ContainerCreated>(c => new ContainerCreated("cid", c.Spec.Name, ContainerRunState.Running, []))
            .On<ContainerStopCommand, DockerContainer>(_ => _docker[1])
            .On<ContainerRemoveCommand, Unit>(_ => Unit.Value)
            .On<HealthProbeCommand, HealthProbeOutcome>(_ => new HealthProbeOutcome(true, 1, 200, TimeSpan.Zero, "", null));
    }

    private async Task WithAsync(Func<AetheraDbContext, Task> action)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<AetheraDbContext>());
    }

    private async Task<Job> WaitAsync(string jobId)
    {
        Job? job = null;
        await GatewayFixture.EventuallyAsync(async () =>
        {
            await WithAsync(async db => job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == Guid.Parse(jobId)));
            return job!.Status is JobStatus.Succeeded or JobStatus.Failed;
        }, "the job to finish", timeoutMs: 20000);
        return job!;
    }

    private async Task<(Tenant Tenant, string Path, Guid App, Guid Server)> MovedAsync()
    {
        var tenant = new Tenant(fixture.Factory, await fixture.Factory.SeedIdentityAsync());
        var server = Guid.Parse((await tenant.CreateServerAsync()).Id());
        var (_, environment) = await tenant.CreateProjectWithEnvironmentAsync();
        var app = Guid.Parse((await tenant.Admin.CreateAsync("/api/v1/applications",
            new { name = "Hub", environmentId = environment, serverId = server, sourceKind = "dockerImage", image = new { image = "acme/hub" }, autoDomain = false })).Id());
        await WithAsync(async db =>
        {
            var row = await db.Workloads.SingleAsync(w => w.Id == app);
            (row.ImportedFrom, row.ImportedId) = ("coolify", CoolifyServer.Id);
            await db.Servers.Where(s => s.Id == server).ExecuteUpdateAsync(u => u.SetProperty(s => s.ProxyHttpPort, 18080).SetProperty(s => s.ProxyHttpsPort, 18443));
            await db.SaveChangesAsync();
        });
        Play();
        var site = CoolifyServer.Site($"https://hub.example.com");
        _docker.Add(CoolifyServer.Container("aethera-bridge-1", new(site.Where(l => l.Key.StartsWith("caddy", StringComparison.Ordinal)))
            { ["aethera.role"] = "bridge", [HandoverPlanner.WorkloadLabel] = app.ToString() }));
        return (tenant, $"/api/v1/servers/{server}/proxy/takeover", app, server);
    }

    private async Task<(int?, int?)> PortsAsync(Guid server)
    {
        (int?, int?) ports = default;
        await WithAsync(async db => ports = await db.Servers.AsNoTracking().Where(s => s.Id == server).Select(s => new ValueTuple<int?, int?>(s.ProxyHttpPort, s.ProxyHttpsPort)).SingleAsync());
        return ports;
    }

    [RequiresDatabaseFact]
    public async Task Prepare_take_over_and_give_back()
    {
        var (tenant, path, app, server) = await MovedAsync();
        await WithAsync(async db =>
        {
            foreach (var d in await db.Domains.IgnoreQueryFilters().Where(d => d.Hostname == "hub.example.com").ToListAsync()) db.Remove(d);
            await db.SaveChangesAsync();
        });
        var before = await tenant.Viewer.GetJsonAsync(path);
        Assert.Equal(("coolify", "prepare"), (before["holder"]!.GetValue<string>(), before["sites"]![0]!["readiness"]!.GetValue<string>()));
        await (await tenant.Admin.PostAsync(path, new { })).AssertProblemAsync(409, "takeover.sites");
        Assert.Equal(HttpStatusCode.Forbidden, (await tenant.Developer.PostAsync(path, new { })).StatusCode);

        // The address is added with what Coolify's proxy had, and the running version is deployed again.
        var prepared = await (await tenant.Admin.PostAsync(path + "/prepare", new { })).ReadAsync();
        Assert.Equal("hub.example.com", Assert.Single(prepared["domains"]!.AsArray())!.GetValue<string>());
        Assert.Empty(prepared["problems"]!.AsArray());
        Assert.Equal(JobStatus.Succeeded, (await WaitAsync(Assert.Single(prepared["deployments"]!.AsArray())!["jobId"]!.GetValue<string>())).Status);
        await WithAsync(async db =>
        {
            var domain = await db.Domains.AsNoTracking().SingleAsync(d => d.WorkloadId == app);
            Assert.Equal(("hub.example.com", 3000, true, true), (domain.Hostname, domain.TargetPort, domain.HttpsEnabled, domain.IsPrimary));
        });
        Assert.Equal("ready", (await tenant.Admin.GetJsonAsync(path))["sites"]![0]!["readiness"]!.GetValue<string>());
        // Twice is no harm.
        Assert.Empty((await (await tenant.Admin.PostAsync(path + "/prepare", new { })).ReadAsync())["deployments"]!.AsArray());

        fixture.Transport.Commands.Clear();
        var job = await WaitAsync((await (await tenant.Admin.PostAsync(path, new { })).ReadAsync()).Id());
        Assert.True(job.Status == JobStatus.Succeeded, job.ErrorJson);
        var command = fixture.Transport.Received<ProxyEnsureCommand>().Single();
        Assert.Equal((80, 443, false), (command.HttpPort, command.HttpsPort, command.Takeover!.GiveBack));
        Assert.Equal(new ProxySiteSpec("hub.example.com", "/", true), Assert.Single(command.Takeover.Sites));
        Assert.Contains("httpChallenge", System.Text.Encoding.UTF8.GetString(command.Config)); // from now on it renews certificates itself
        Assert.Equal((null, null), await PortsAsync(server));
        Assert.Equal("aethera", (await tenant.Admin.GetJsonAsync(path))["holder"]!.GetValue<string>());
        await (await tenant.Admin.PostAsync(path, new { })).AssertProblemAsync(409, "takeover.already_done");
        Assert.Single(await tenant.AuditAsync(action: "server.proxy_takeover_requested"));

        // An application alone cannot go back now.
        _docker.Add(CoolifyServer.Container(CoolifyServer.Id + "-1", CoolifyServer.Site("https://hub.example.com"), state: ContainerRunState.Exited));
        await (await tenant.Admin.PostAsync($"/api/v1/applications/{app}/handover/revert", new { })).AssertProblemAsync(409, "handover.blocked");

        fixture.Transport.Commands.Clear();
        job = await WaitAsync((await (await tenant.Admin.PostAsync(path + "/revert", new { })).ReadAsync()).Id());
        Assert.True(job.Status == JobStatus.Succeeded, job.ErrorJson);
        command = fixture.Transport.Received<ProxyEnsureCommand>().Single();
        Assert.Equal((18080, 18443, true, 1), (command.HttpPort, command.HttpsPort, command.Takeover!.GiveBack, command.Takeover.Sites.Count));
        Assert.Equal((18080, 18443), await PortsAsync(server));
    }

    [RequiresDatabaseFact]
    public async Task A_failed_takeover_keeps_the_stored_ports_and_lost_sites_need_a_yes()
    {
        var (tenant, path, _, server) = await MovedAsync();
        _docker.Add(CoolifyServer.Container("elsewhereelsewhere-1", CoolifyServer.Site("https://other.example.com", id: "elsewhereelsewhere")));
        await (await tenant.Admin.PostAsync(path, new { })).AssertProblemAsync(409, "takeover.sites");
        fixture.Transport.Fail<ProxyEnsureCommand, ProxyEnsured>(CommandErrorCode.Internal, "nothing was changed: not every site works through the new proxy");
        var job = await WaitAsync((await (await tenant.Admin.PostAsync(path, new { leaveSites = true })).ReadAsync()).Id());
        Assert.Equal((JobStatus.Failed, "takeover.failed"), (job.Status, JsonNode.Parse(job.ErrorJson!)!["code"]!.GetValue<string>()));
        Assert.Contains("nothing was changed", job.ErrorJson);
        Assert.Equal((18080, 18443), await PortsAsync(server));

        _docker.RemoveAt(0);
        Assert.Equal("none", (await tenant.Admin.GetJsonAsync(path))["holder"]!.GetValue<string>());
        await (await tenant.Admin.PostAsync(path + "/revert", new { })).AssertProblemAsync(409, "takeover.nothing");
    }
}
