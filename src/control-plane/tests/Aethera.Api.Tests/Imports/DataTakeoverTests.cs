using System.Net;
using System.Text.Json.Nodes;
using Aethera.Api.Tests.Agents;
using Aethera.Api.Tests.Resources;
using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Engine.Deployments;
using Aethera.Infrastructure.Handover;
using Aethera.Infrastructure.Persistence;
using Aethera.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aethera.Api.Tests.Imports;

public sealed class DataPlanTests
{
    private const string Id = CoolifyServer.Id;
    private static readonly Dictionary<string, string> Managed = new() { ["coolify.managed"] = "true" };

    private static Service Postgres() => new()
    {
        Name = "db", Slug = "db", EnvironmentId = Guid.NewGuid(), ServerId = Guid.NewGuid(), TemplateKey = "postgres", Image = "postgres:17-alpine", ImportedFrom = "coolify", ImportedId = Id,
        Volumes = [new Volume { Name = "data", MountPath = "/var/lib/postgresql/data" }],
    };

    private static DockerContainer Database(ContainerRunState state = ContainerRunState.Running) => CoolifyServer.Container(Id, Managed, "postgres:17-alpine", state,
        [new(MountKind.Volume, "postgres-data-" + Id, "/var/lib/postgresql/data"), new(MountKind.Bind, "/data/coolify/x.conf", "/etc/postgresql/postgresql.conf", true), new(MountKind.Volume, new string('a', 64), "/unused")]);

    [Fact]
    public void A_database_needs_no_proxy_and_brings_its_volume_and_its_port()
    {
        var db = Postgres();
        // Coolify gives the nginx that opens a database no label.
        var proxy = CoolifyServer.Container(Id + "-proxy", image: "nginx:stable-alpine") with { Ports = [new(5433, 5433, "0.0.0.0"), new(5433, 5433, "::")] };
        var plan = HandoverPlanner.Build(db, [Database(), proxy], deployed: false);

        Assert.Equal((HandoverState.Coolify, 0, null), (plan.State, plan.Blockers.Count, plan.DataBlocker));
        Assert.Equal(new DataVolume(Id, null, "/var/lib/postgresql/data", "postgres-data-" + Id, VolumeNames.DockerName("db", db.Id, "data")), Assert.Single(plan.Volumes));
        Assert.Equal((new FormerPort(5433, 0, false), Id + "-proxy"), (Assert.Single(plan.Ports), plan.PortProxy));
        Assert.Equal([Id], plan.Former.Select(f => f.Name)); // the nginx is not a copy of the database
        Assert.Contains("no container of this service", Assert.Single(HandoverPlanner.Build(db, [], false).Blockers));
    }

    [Fact]
    public void Data_without_a_place_here_is_said_and_compose_volumes_are_read_from_its_containers()
    {
        var app = new Application { Name = "Hub", Slug = "hub", SourceKind = ApplicationSourceKind.Compose, EnvironmentId = Guid.NewGuid(), ImportedFrom = "coolify", ImportedId = Id };
        var old = CoolifyServer.Container($"influxdb-{Id}-1", Managed, mounts:
            [new(MountKind.Volume, Id + "_influx", "/var/lib/influxdb2"), new(MountKind.Volume, Id + "_extra", "/extra"), new(MountKind.Bind, "/srv/files", "/files")]);
        var own = new Dictionary<string, string> { ["aethera.managed"] = "true", ["aethera.workload"] = app.Id.ToString(), ["com.docker.compose.service"] = "influxdb" };
        var here = CoolifyServer.Container("hub-influxdb-1", own, state: ContainerRunState.Exited, mounts: [new(MountKind.Volume, "hub_influx", "/var/lib/influxdb2/")]);
        var writer = CoolifyServer.Container("someone-else", Managed, mounts: [new(MountKind.Volume, Id + "_influx", "/x")]);

        var plan = HandoverPlanner.Build(app, [old, here, writer], deployed: true);
        Assert.Empty(plan.Blockers); // nothing comes in through the proxy, but there is data to move
        Assert.Equal(("influxdb", Id + "_influx", "hub_influx"), (plan.Volumes[0].Service, plan.Volumes[0].Source, plan.Volumes[0].Target));
        Assert.Contains("/files, the folder /srv/files", plan.DataBlocker);
        Assert.Contains("/extra: no volume here", plan.DataBlocker);
        Assert.Contains(plan.Warnings, w => w.StartsWith("someone-else writes to the same volume", StringComparison.Ordinal));
    }

    [Fact]
    public void The_state_of_a_move_is_known_without_a_bridge()
    {
        var db = Postgres();
        db.FormerContainers = [Id];
        Assert.Equal(HandoverState.Unfinished, HandoverPlanner.Build(db, [Database(ContainerRunState.Exited)], true).State);
        db.DataMovedAt = DateTimeOffset.UtcNow;
        var moved = HandoverPlanner.Build(db, [Database(ContainerRunState.Exited)], true);
        Assert.Equal((HandoverState.Aethera, 0, 0), (moved.State, moved.Volumes.Count, moved.Warnings.Count));
        Assert.Contains("either of the two", Assert.Single(HandoverPlanner.Build(db, [Database()], true).Warnings));

        Assert.True(HandoverPlanner.KeepsData(Id, [Database()]));
        Assert.False(HandoverPlanner.KeepsData(Id, [Database(ContainerRunState.Exited)]));
    }

    [Fact]
    public void A_moved_database_stands_in_every_network_its_copy_stood_in()
    {
        var db = Postgres();
        var own = new Dictionary<string, string> { ["aethera.workload"] = db.Id.ToString() };
        var environment = DeploymentPlanBuilder.EnvironmentNetwork(db.EnvironmentId);
        var former = CoolifyServer.Container(Id, Managed, state: ContainerRunState.Exited, networks: ["coolify", environment, "aethera-env-22222222"]);
        var before = CoolifyServer.Container("db-1", own, networks: [environment, "aethera-env-33333333", "db_default"]);
        var after = CoolifyServer.Container("db-2", own, networks: [environment]);
        var places = FormerNeighbours.Places(db, [former, after], [before]);
        Assert.Equal([("coolify", "db-2"), ("aethera-env-22222222", "db-2"), ("aethera-env-33333333", "db-2")], places.Select(p => (p.Network, p.Container)));
        Assert.All(places, p => Assert.Equal([Id], p.Names));
        Assert.Equal(["aethera-env-33333333"], FormerNeighbours.Places(db, [after], [before]).Select(p => p.Network)); // also when Coolify is gone
    }
}

/// <summary>The move of data against a server whose Docker is played by a dictionary: the order of the steps, and what happens when one fails.</summary>
public sealed class DataTakeoverApiTests(HandoverFixture fixture) : IClassFixture<HandoverFixture>
{
    private const string Id = CoolifyServer.Id;

    private readonly Dictionary<string, DockerContainer> _docker = [];
    private readonly List<string> _steps = [];
    private readonly HashSet<string> _volumes = [];
    private readonly Dictionary<string, string> _names = []; // container id -> name
    private Func<string, bool> _healthy = _ => true;
    private string _appendOnly = "yes";
    private int _restoredBytes = 5000;

    private static readonly Dictionary<string, string> Managed = new() { ["coolify.managed"] = "true" };

    private string NameOf(string nameOrId) => _names.GetValueOrDefault(nameOrId, nameOrId);

    private static string Short(string name) =>
        name == Id || name.StartsWith(Id + "-1", StringComparison.Ordinal) ? "old" : name == Id + "-proxy" ? "old-port"
        : name.StartsWith("aethera-", StringComparison.Ordinal) ? string.Join('-', name.Split('-')[..2]) : "new";

    private void Play(params DockerContainer[] coolify)
    {
        foreach (var c in coolify) _docker[HandoverName(c)] = c;
        void Do(string verb, string name) { lock (_steps) _steps.Add($"{verb} {Short(name)}"); }
        DockerContainer Set(string nameOrId, ContainerRunState state, string verb)
        {
            var name = NameOf(nameOrId);
            Do(verb, name);
            return _docker[name] = _docker[name] with { State = state };
        }

        fixture.Transport.Commands.Clear();
        PlayArchives();
        fixture.Transport
            .On<ContainerListCommand, IReadOnlyList<DockerContainer>>(_ => _docker.Values.ToList())
            .On<ContainerInspectCommand, DockerContainer>(c => _docker[NameOf(c.Container)])
            .On<ImagePullCommand, ImagePulled>(_ => new ImagePulled("sha256:img", "sha256:dig", 1, [], false))
            .On<ImageInspectCommand, DockerImage>(c => new DockerImage("sha256:img", [c.Image], [], 1, null, new Dictionary<string, string>(), "amd64", "linux", 0))
            .On<ImageRemoveCommand, Unit>(_ => Unit.Value)
            .On<NetworkCreateCommand, DockerNetwork>(c => new DockerNetwork("n", c.NetworkName, "bridge", "local", false, true, false, [], new Dictionary<string, string>(), null, []))
            .On<NetworkConnectCommand, Unit>(c => { lock (_steps) _steps.Add($"join {Short(NameOf(c.Container))} {(c.Network == "coolify" ? "coolify" : "env")} {string.Join(',', c.Aliases ?? [])}".TrimEnd()); return Unit.Value; })
            .On<ProxyEnsureCommand, ProxyEnsured>(_ => new ProxyEnsured("traefik", "proxy-1", "v3.1", true, true, "abc"))
            .On<VolumeListCommand, IReadOnlyList<DockerVolume>>(_ => _docker.Values.SelectMany(c => c.Mounts).Select(m => m.Source).Concat(_volumes).Distinct()
                .Select(v => new DockerVolume(v, "local", "/v", new Dictionary<string, string>(), null, 1000, 1)).ToList())
            .On<VolumeCreateCommand, DockerVolume>(c => { _volumes.Add(c.VolumeName); return new DockerVolume(c.VolumeName, "local", "/v", new Dictionary<string, string>(), null, 0, 0); })
            .On<ContainerCreateCommand, ContainerCreated>(c =>
            {
                Do("create", c.Spec.Name);
                var id = "id-" + c.Spec.Name;
                _names[id] = c.Spec.Name;
                _docker[c.Spec.Name] = CoolifyServer.Container(c.Spec.Name, new Dictionary<string, string>(c.Spec.Labels ?? new Dictionary<string, string>()), c.Spec.Image,
                    mounts: c.Spec.Mounts?.ToList(), networks: [.. (c.Spec.Networks ?? []).Select(n => n.Network)]) with { Id = id, Ports = c.Spec.Ports?.ToList() ?? [] };
                return new ContainerCreated(id, c.Spec.Name, ContainerRunState.Running, []);
            })
            .On<ContainerStopCommand, DockerContainer>(c => Set(c.Container, ContainerRunState.Exited, "stop"))
            .On<ContainerStartCommand, DockerContainer>(c => Set(c.Container, ContainerRunState.Running, "start"))
            .On<ContainerRemoveCommand, Unit>(c => { Do("remove", NameOf(c.Container)); _docker.Remove(NameOf(c.Container)); return Unit.Value; })
            .On<ContainerExecCommand, ContainerExecOutcome>(_ => new ContainerExecOutcome(0, $"appendonly\n{_appendOnly}\n", false, TimeSpan.Zero))
            .On<BackupDeleteCommand, Unit>(_ => Unit.Value)
            .On<BackupRestoreCommand, BackupRestoreOutcome>(_ => { lock (_steps) _steps.Add("restore"); return new BackupRestoreOutcome(_restoredBytes, TimeSpan.Zero); })
            .On<HealthProbeCommand, HealthProbeOutcome>(c =>
            {
                var name = c.Target switch { ContainerHealthProbeTarget t => NameOf(t.Container), TcpProbeTarget t => NameOf(t.Host), _ => "" };
                var ok = name.Length == 0 || _healthy(Short(name));
                return new HealthProbeOutcome(ok, 1, ok ? 200 : 0, TimeSpan.Zero, ok ? "" : "refused", null);
            });
    }

    private void PlayArchives() => fixture.Transport.On<BackupRunCommand, BackupRunOutcome>(c =>
    {
        lock (_steps) _steps.Add(((LocalBackupLocationSpec)c.Target).Path.Contains("-before-", StringComparison.Ordinal) ? "archive new" : "archive old");
        return new BackupRunOutcome(c.BackupId, 5000, 5100, "sha", TimeSpan.Zero);
    });

    private static string HandoverName(DockerContainer c) => c.Name.TrimStart('/');

    private static DockerContainer OldDatabase(string volume = "postgres-data", string path = "/var/lib/postgresql/data") =>
        CoolifyServer.Container(Id, Managed, "postgres:17", mounts: [new(MountKind.Volume, volume, path)]);

    private static DockerContainer OldPort() => CoolifyServer.Container(Id + "-proxy", Managed, "nginx") with { Ports = [new(5433, 5433)] };

    private async Task<(Tenant Tenant, string Base, Guid Id)> ServiceAsync(string template = "postgres")
    {
        var tenant = new Tenant(fixture.Factory, await fixture.Factory.SeedIdentityAsync());
        var server = await tenant.CreateServerAsync();
        var (_, environment) = await tenant.CreateProjectWithEnvironmentAsync();
        var service = await tenant.Admin.CreateAsync("/api/v1/services", new { name = "Db", environmentId = environment, serverId = server.Id(), templateKey = template });
        var id = Guid.Parse(service.Id());
        await WithAsync(async db => { var row = await db.Workloads.SingleAsync(w => w.Id == id); (row.ImportedFrom, row.ImportedId) = ("coolify", Id); await db.SaveChangesAsync(); });
        return (tenant, $"/api/v1/services/{id}", id);
    }

    private async Task WithAsync(Func<AetheraDbContext, Task> action)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<AetheraDbContext>());
    }

    private async Task<Workload> RowAsync(Guid id)
    {
        Workload? row = null;
        await WithAsync(async db => row = await db.Workloads.AsNoTracking().Include(w => w.Ports).SingleAsync(w => w.Id == id));
        return row!;
    }

    private async Task<Job> RunAsync(Tenant tenant, string path, object? body = null)
    {
        lock (_steps) _steps.Clear();
        var response = await tenant.Admin.PostAsync(path, body ?? new { });
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        var node = await response.ReadAsync();
        var id = Guid.Parse(node["jobId"]?.GetValue<string>() ?? node.Id());
        Job? job = null;
        await GatewayFixture.EventuallyAsync(async () =>
        {
            await WithAsync(async db => job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id));
            return job!.Status is JobStatus.Succeeded or JobStatus.Failed;
        }, "the job to finish", timeoutMs: 20000);
        return job!;
    }

    private static string ErrorOf(Job job) => JsonNode.Parse(job.ErrorJson!)!["code"]!.GetValue<string>();

    [RequiresDatabaseFact]
    public async Task A_database_moves_with_its_data_its_name_and_its_port_and_back()
    {
        Play(OldDatabase(), OldPort());
        var (tenant, path, id) = await ServiceAsync();
        var before = await tenant.Admin.GetJsonAsync(path + "/handover");
        Assert.Equal(("coolify", true, 5433, 1000), (before["state"]!.GetValue<string>(), before["canSwitch"]!.GetValue<bool>(), before["ports"]![0]!.GetValue<int>(), before["volumes"]![0]!["sizeBytes"]!.GetValue<int>()));

        var job = await RunAsync(tenant, path + "/handover/switch");
        Assert.True(job.Status == JobStatus.Succeeded, job.ErrorJson);
        // The rehearsal on the empty volume comes first; nothing is created before both of Coolify's containers are stopped and the data is here.
        Assert.Equal(["archive new", "stop old-port", "stop old", "archive old", "restore", "create new", $"join new coolify {Id}"], _steps);
        var spec = fixture.Transport.Received<ContainerCreateCommand>().Last().Spec;
        Assert.Equal((5432, 5433), (spec.Ports![0].ContainerPort, spec.Ports[0].HostPort));
        Assert.Contains(spec.Networks!, n => n.Aliases?.Contains(Id) == true);
        var restore = fixture.Transport.Received<BackupRestoreCommand>().Single();
        Assert.Equal((new VolumeRestoreSink(spec.Mounts![0].Source, null, true), "sha"), ((VolumeRestoreSink)restore.Sink, restore.ExpectedSha256));
        // The agent answers a repeated key with its earlier answer: every look at the server needs a key of its own.
        var looks = fixture.Transport.Commands.Where(c => c.Command is ContainerListCommand && c.Options.JobId == job.Id).Select(c => c.Options.IdempotencyKey).ToList();
        Assert.True(looks.Count > 3);
        Assert.Equal(looks.Count, looks.Distinct().Count());
        var row = await RowAsync(id);
        Assert.NotNull(row.DataMovedAt);
        Assert.Equal([Id, Id + "-proxy"], row.FormerContainers!);
        Assert.Equal(5433, row.Ports.Single().PublishedPort); // the next deployment opens it too
        Assert.Equal("aethera", (await tenant.Admin.GetJsonAsync(path + "/handover"))["state"]!.GetValue<string>());
        await (await tenant.Admin.PostAsync(path + "/handover/switch", new { })).AssertProblemAsync(409, "handover.already_switched");
        Assert.Single(await tenant.AuditAsync(action: "service.handover_switch_requested"));

        job = await RunAsync(tenant, path + "/handover/revert");
        Assert.True(job.Status == JobStatus.Succeeded, job.ErrorJson);
        Assert.Equal(["stop new", "start old", "start old-port", "join old env"], _steps);
        row = await RowAsync(id);
        Assert.Equal((null, null, WorkloadStatus.Stopped, DesiredState.Stopped), (row.DataMovedAt, row.FormerContainers, row.Status, row.DesiredState));

        // Once more: what was written here meanwhile is archived before Coolify's data replaces it.
        fixture.Transport.Commands.Clear();
        job = await RunAsync(tenant, path + "/handover/switch");
        Assert.True(job.Status == JobStatus.Succeeded, job.ErrorJson);
        Assert.Empty(fixture.Transport.Received<BackupDeleteCommand>());
        Assert.Equal(2, fixture.Transport.Received<BackupRunCommand>().Count);
    }

    [RequiresDatabaseFact]
    public async Task A_database_that_does_not_come_up_goes_back_to_Coolify()
    {
        Play(OldDatabase());
        _healthy = name => name != "new";
        var (tenant, path, id) = await ServiceAsync();
        Assert.Equal(JobStatus.Failed, (await RunAsync(tenant, path + "/handover/switch")).Status);
        Assert.Equal(["archive new", "stop old", "archive old", "restore", "create new", "stop new", "start old", "join old env"], _steps);
        var row = await RowAsync(id);
        Assert.Equal((null, null, WorkloadStatus.Failed), (row.DataMovedAt, row.FormerContainers, row.Status));
        Assert.Equal("coolify", (await tenant.Admin.GetJsonAsync(path + "/handover"))["state"]!.GetValue<string>());
    }

    [RequiresDatabaseFact]
    public async Task An_incomplete_copy_never_starts()
    {
        Play(OldDatabase());
        _restoredBytes = 4999;
        var (tenant, path, _) = await ServiceAsync();
        var job = await RunAsync(tenant, path + "/handover/switch");
        Assert.Equal((JobStatus.Failed, "handover.copy_failed"), (job.Status, ErrorOf(job)));
        Assert.Equal(["archive new", "stop old", "archive old", "restore", "start old"], _steps);
    }

    [RequiresDatabaseFact]
    public async Task What_can_go_wrong_early_goes_wrong_before_Coolify_is_touched()
    {
        Play(OldDatabase());
        fixture.Transport.Fail<BackupRunCommand, BackupRunOutcome>(CommandErrorCode.Internal, "tar: broken");
        var (tenant, path, id) = await ServiceAsync();
        var job = await RunAsync(tenant, path + "/handover/switch");
        Assert.Equal((JobStatus.Failed, "handover.archive_failed"), (job.Status, ErrorOf(job)));
        Assert.Empty(_steps);
        Assert.Null((await RowAsync(id)).FormerContainers);

        PlayArchives();
        await WithAsync(async db =>
        {
            db.MetricSamples.Add(new MetricSample { ServerId = (await db.Workloads.SingleAsync(w => w.Id == id)).ServerId, Timestamp = DateTimeOffset.UtcNow, DiskTotalBytes = 100L << 30, DiskUsedBytes = (100L << 30) - 5000 });
            await db.SaveChangesAsync();
        });
        job = await RunAsync(tenant, path + "/handover/switch");
        Assert.Equal((JobStatus.Failed, "handover.disk_full"), (job.Status, ErrorOf(job)));
        Assert.Empty(_steps);
    }

    [RequiresDatabaseFact]
    public async Task Redis_without_an_append_only_file_is_refused_because_it_would_come_up_empty()
    {
        Play(CoolifyServer.Container(Id, Managed, "redis:7.2", mounts: [new(MountKind.Volume, "redis-data", "/data")]));
        _appendOnly = "no";
        var (tenant, path, _) = await ServiceAsync("redis");
        var job = await RunAsync(tenant, path + "/handover/switch");
        Assert.Equal((JobStatus.Failed, "handover.redis_snapshots"), (job.Status, ErrorOf(job)));
        Assert.DoesNotContain("stop old", _steps);
        var ask = fixture.Transport.Received<ContainerExecCommand>().Single();
        Assert.DoesNotContain(ask.Argv, a => a.Contains(ask.Env!.Single().Secret!.Value, StringComparison.Ordinal)); // never on the command line

        _appendOnly = "yes";
        Assert.Equal(JobStatus.Succeeded, (await RunAsync(tenant, path + "/handover/switch", new { publishPorts = false })).Status);
    }

    [RequiresDatabaseFact]
    public async Task Without_a_move_a_deployment_leaves_the_name_to_the_database_that_has_the_data()
    {
        Play(OldDatabase());
        var (tenant, path, id) = await ServiceAsync();
        Assert.Equal(JobStatus.Succeeded, (await RunAsync(tenant, path + "/deployments")).Status);
        Assert.DoesNotContain(fixture.Transport.Received<ContainerCreateCommand>().Last().Spec.Networks!, n => n.Aliases?.Contains(Id) == true);
        Assert.DoesNotContain(_steps, s => s.Contains("old", StringComparison.Ordinal) || s.StartsWith("join", StringComparison.Ordinal));

        // The empty one that runs is stopped before the copy, and what it had is archived.
        Assert.Equal(JobStatus.Succeeded, (await RunAsync(tenant, path + "/handover/switch")).Status);
        Assert.Equal("stop new", _steps[0]);
        Assert.True(_steps.IndexOf("restore") < _steps.IndexOf("create new"));
        Assert.Contains(fixture.Transport.Received<ContainerCreateCommand>().Last().Spec.Networks!, n => n.Aliases?.Contains(Id) == true);
        Assert.NotNull((await RowAsync(id)).DataMovedAt);
    }

    [RequiresDatabaseFact]
    public async Task Visitors_of_an_application_wait_at_the_bridge_while_its_volume_is_copied()
    {
        Play(CoolifyServer.Proxy(), CoolifyServer.Container(Id + "-134249", CoolifyServer.Site("https://hub.example.com"), mounts: [new(MountKind.Volume, "uploads", "/app/uploads")]));
        var tenant = new Tenant(fixture.Factory, await fixture.Factory.SeedIdentityAsync());
        var server = await tenant.CreateServerAsync();
        var (_, environment) = await tenant.CreateProjectWithEnvironmentAsync();
        var app = await tenant.Admin.CreateAsync("/api/v1/applications",
            new { name = "Hub", environmentId = environment, serverId = server.Id(), sourceKind = "dockerImage", image = new { image = "acme/hub" }, autoDomain = false });
        var id = Guid.Parse(app.Id());
        await WithAsync(async db =>
        {
            var row = await db.Workloads.Include(w => w.Volumes).SingleAsync(w => w.Id == id);
            (row.ImportedFrom, row.ImportedId) = ("coolify", Id);
            db.Volumes.Add(new Volume { WorkloadId = id, Name = "uploads", MountPath = "/app/uploads" });
            await db.SaveChangesAsync();
        });
        var path = $"/api/v1/applications/{id}";
        await (await tenant.Admin.PostAsync(path + "/handover/switch", new { })).AssertProblemAsync(409, "handover.blocked"); // try it out here first
        Assert.Equal(JobStatus.Succeeded, (await RunAsync(tenant, path + "/deployments")).Status);

        var job = await RunAsync(tenant, path + "/handover/switch");
        Assert.True(job.Status == JobStatus.Succeeded, job.ErrorJson);
        Assert.Equal(["stop new", "archive new", "create aethera-bridge", "create aethera-guard", "stop old", "archive old", "restore", "create new"],
            _steps.Where(s => !s.StartsWith("join", StringComparison.Ordinal) && !s.StartsWith("remove", StringComparison.Ordinal)));
        Assert.Equal(["--hold", "30m"], fixture.Transport.Received<ContainerCreateCommand>().First(c => c.Spec.Name.StartsWith("aethera-bridge", StringComparison.Ordinal)).Spec.Command!.TakeLast(2));

        // The way back starts Coolify's copy first: no port of the server is in the way.
        Assert.Equal(JobStatus.Succeeded, (await RunAsync(tenant, path + "/handover/revert")).Status);
        Assert.Equal(("start old", "stop new"), (_steps[0], _steps[^1]));

        // Without copying, it is the switch of ADR 0019, and the volume stays where it is.
        fixture.Transport.Commands.Clear();
        var here = _docker.Single(c => c.Value.Labels.GetValueOrDefault("aethera.workload") == id.ToString());
        _docker[here.Key] = here.Value with { State = ContainerRunState.Running };
        Assert.Equal(JobStatus.Succeeded, (await RunAsync(tenant, path + "/handover/switch", new { copyData = false })).Status);
        Assert.Empty(fixture.Transport.Received<BackupRunCommand>());
    }
}
