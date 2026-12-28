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

public sealed class CoolifyRemovalPlannerTests
{
    private const string Id = CoolifyServer.Id;
    private const string Shop = "shop1exampleapplication1";
    private static readonly Dictionary<string, string> Managed = new() { ["coolify.managed"] = "true" };

    private static DockerContainer C(string name, Dictionary<string, string>? labels = null, ContainerRunState state = ContainerRunState.Running, string? volume = null, string image = "x", params string[] networks) =>
        CoolifyServer.Container(name, labels ?? Managed, image, state, volume is null ? null : [new(MountKind.Volume, volume, "/data")], networks);

    private static Service Db(bool moved) => new()
    {
        Name = "db", Slug = "db", TemplateKey = "postgres", Image = "postgres", EnvironmentId = Guid.NewGuid(), ImportedFrom = "coolify", ImportedId = Id,
        DataMovedAt = moved ? DateTimeOffset.UtcNow : null, CurrentDeploymentId = Guid.NewGuid(),
    };

    private static DockerContainer Here(Workload w, params string[] networks) => C(w.Slug + "-1", new() { ["aethera.managed"] = "true", ["aethera.workload"] = w.Id.ToString() }, volume: w.Slug + "-data",
        networks: [DeploymentPlanBuilder.EnvironmentNetwork(w.EnvironmentId), .. networks]);

    private static string Named(DockerContainer c) => c.Name.TrimStart('/');

    private static DockerContainer Proxy(ContainerRunState state = ContainerRunState.Exited) => CoolifyServer.Proxy() with { State = state };

    [Fact]
    public void What_belongs_to_Coolify_is_told_from_everything_else()
    {
        var db = Db(moved: true);
        var plan = CoolifyRemovalPlanner.Build(
        [
            C("coolify-db", [], volume: "coolify-db"), C("coolify", []), Proxy(), C("r4nd0mr4nd0mr4nd0mr4nd0m", [], image: "ghcr.io/coollabsio/coolify-helper:1.0"),
            C(Id, state: ContainerRunState.Exited, volume: "old-data"), C(Id + "-proxy", [], ContainerRunState.Exited, image: "nginx"), Here(db, "coolify"),
            C("aethera-bridge-1", new() { ["aethera.managed"] = "true", ["aethera.role"] = "bridge", [HandoverPlanner.WorkloadLabel] = db.Id.ToString() }),
            C("my-nginx", [], networks: "bridge"), C("some-proxy", [], networks: "bridge"), C("coolify-exporter", [], networks: "bridge"),
        ], [db]);

        Assert.True(plan.Present);
        Assert.Empty(plan.Blockers);
        Assert.Equal(["coolify", "r4nd0mr4nd0mr4nd0mr4nd0m", "coolify-db", "coolify-proxy"], plan.Platform.Select(Named)); // what starts others goes first
        var resource = Assert.Single(plan.Resources);
        Assert.Equal((CoolifyResourceState.Moved, false, "db"), (resource.State, resource.NeedsConsent, resource.Name));
        Assert.Equal([Id, Id + "-proxy"], resource.Containers.Select(Named));
        Assert.Equal(["aethera-bridge-1"], plan.Helpers.Select(Named));
        Assert.Equal([("coolify-db", "Coolify"), ("old-data", "db")], plan.Volumes.Select(v => (v.Name, v.Owner)));
        var network = Assert.Single(plan.Networks, n => n.Name == "coolify");
        Assert.Equal(["db-1"], network.Disconnect); // Aethera's database only stood in for its copy there
        Assert.Empty(plan.Warnings);
    }

    [Fact]
    public void What_would_be_lost_needs_consent()
    {
        CoolifyResource Judge(Workload? w, params DockerContainer[] containers) => Assert.Single(CoolifyRemovalPlanner.Build(containers, w is null ? [] : [w]).Resources);
        var moved = Db(true);
        var there = Db(false);

        Assert.Equal(CoolifyResourceState.Moved, Judge(moved, C(Id, state: ContainerRunState.Exited, volume: "v"), Here(moved)).State);
        // Coolify started it again: whatever was written there since is not here.
        Assert.Contains("started it again", Judge(moved, C(Id, volume: "v"), Here(moved)).Reason);
        // Moved, but down here: the copy is the way back.
        Assert.Equal(CoolifyResourceState.Active, Judge(moved, C(Id, state: ContainerRunState.Exited, volume: "v")).State);
        Assert.Equal(CoolifyResourceState.Active, Judge(there, C(Id, volume: "v"), Here(there)).State);
        Assert.Equal(CoolifyResourceState.Unmoved, Judge(there, C(Id, state: ContainerRunState.Exited, volume: "v"), Here(there)).State);
        // Not in Aethera at all.
        Assert.Equal(CoolifyResourceState.Active, Judge(null, C(Shop + "-1")).State);
        Assert.Equal(CoolifyResourceState.Unmoved, Judge(null, C(Shop + "-1", state: ContainerRunState.Exited, volume: "v")).State);
        var idle = Judge(null, C("web-" + Shop, new(Managed) { ["coolify.resourceName"] = "Shop" }, ContainerRunState.Exited));
        Assert.Equal((CoolifyResourceState.Idle, false, Shop, "Shop"), (idle.State, idle.NeedsConsent, idle.Id, idle.Name));
    }

    [Fact]
    public void An_application_without_data_counts_as_moved_once_its_visitors_are_here()
    {
        var app = new Application { Name = "Hub", Slug = "hub", EnvironmentId = Guid.NewGuid(), ImportedFrom = "coolify", ImportedId = Id, CurrentDeploymentId = Guid.NewGuid() };
        var old = CoolifyServer.Container(Id + "-1", CoolifyServer.Site("https://hub.example.com"));
        var before = CoolifyRemovalPlanner.Build([Proxy(ContainerRunState.Running), old, Here(app)], [app]);
        Assert.Contains("ports 80 and 443", Assert.Single(before.Blockers));
        Assert.Equal(CoolifyResourceState.Active, before.Resources[0].State);
        Assert.Equal(CoolifyResourceState.Moved, CoolifyRemovalPlanner.Build([Proxy(), old, Here(app)], [app]).Resources[0].State);
    }

    [Fact]
    public void Volumes_and_networks_somebody_else_uses_stay()
    {
        var plan = CoolifyRemovalPlanner.Build([C(Shop + "-1", volume: "shared", networks: ["coolify", Shop]), C("mine", [], volume: "shared", networks: ["coolify"])], []);
        Assert.Empty(plan.Volumes);
        Assert.Equal([Shop], plan.Networks.Select(n => n.Name));
        Assert.Equal(2, plan.Warnings.Count);
        Assert.All(plan.Warnings, w => Assert.Contains("mine", w));
        Assert.False(CoolifyRemovalPlanner.Build([C("mine", [])], []).Present);
    }

    [Fact]
    public void An_application_whose_copy_is_gone_is_simply_here()
    {
        var app = new Application { Name = "Hub", Slug = "hub", EnvironmentId = Guid.NewGuid(), ImportedFrom = "coolify", ImportedId = Id };
        var plan = HandoverPlanner.Build(app, [Here(app)], deployed: true);
        Assert.Equal((HandoverState.Aethera, 0, 0), (plan.State, plan.Former.Count, plan.Blockers.Count));
        Assert.Contains("no longer exists", plan.RevertBlocker);
    }
}

public sealed class CoolifyRemovalApiTests(HandoverFixture fixture) : IClassFixture<HandoverFixture>
{
    private const string Id = CoolifyServer.Id;
    private readonly Dictionary<string, DockerContainer> _docker = [];
    private readonly HashSet<string> _volumes = ["old-data", "coolify-db", "precious"];
    private readonly List<string> _steps = [];

    private void Play()
    {
        fixture.Transport.Commands.Clear();
        void Step(string s) { lock (_steps) _steps.Add(s); }
        fixture.Transport
            .On<ContainerListCommand, IReadOnlyList<DockerContainer>>(_ => _docker.Values.ToList())
            .On<VolumeListCommand, IReadOnlyList<DockerVolume>>(_ => _volumes.Select(v => new DockerVolume(v, "local", "/v", new Dictionary<string, string>(), null, 1000, 0)).ToList())
            .On<ContainerStopCommand, DockerContainer>(c => _docker[c.Container] = _docker[c.Container] with { State = ContainerRunState.Exited })
            .On<ContainerRemoveCommand, Unit>(c => { Step("container " + c.Container); _docker.Remove(c.Container); return Unit.Value; })
            .On<NetworkDisconnectCommand, Unit>(c => { Step($"disconnect {c.Container} {c.Network}"); return Unit.Value; })
            .On<NetworkRemoveCommand, Unit>(c => { Step("network " + c.Network); return Unit.Value; })
            .On<VolumeRemoveCommand, Unit>(c => { Step("volume " + c.VolumeName); _volumes.Remove(c.VolumeName); return Unit.Value; })
            .On<BackupRunCommand, BackupRunOutcome>(c => { Step("archive " + ((VolumeArchiveSource)c.Source).Volume); return new BackupRunOutcome(c.BackupId, 50, 60, "sha", TimeSpan.Zero); })
            .On<BackupDeleteCommand, Unit>(c => { Step($"archives {c.Locations.Count}"); return Unit.Value; });
    }

    private async Task WithAsync(Func<AetheraDbContext, Task> action)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<AetheraDbContext>());
    }

    private void Add(DockerContainer c) => _docker[c.Name.TrimStart('/')] = c;

    private async Task<(Tenant Tenant, string Path, string Name, Guid Service)> ServerAsync()
    {
        var tenant = new Tenant(fixture.Factory, await fixture.Factory.SeedIdentityAsync());
        var server = await tenant.CreateServerAsync();
        var (_, environment) = await tenant.CreateProjectWithEnvironmentAsync();
        var id = Guid.Parse((await tenant.Admin.CreateAsync("/api/v1/services", new { name = "Db", environmentId = environment, serverId = server.Id(), templateKey = "postgres" })).Id());
        await WithAsync(async db =>
        {
            var row = await db.Workloads.SingleAsync(w => w.Id == id);
            (row.ImportedFrom, row.ImportedId, row.DataMovedAt, row.FormerContainers) = ("coolify", Id, DateTimeOffset.UtcNow, [Id]);
            db.CoolifyLeftovers.Add(new CoolifyLeftover { ServerId = row.ServerId, Kind = CoolifyLeftoverKind.Archive, Name = "coolify/db/1.tar.gz.aeb", Source = "old-data", SizeBytes = 700 });
            await db.SaveChangesAsync();
        });
        var managed = new Dictionary<string, string> { ["coolify.managed"] = "true" };
        Add(CoolifyServer.Container("coolify", []));
        Add(CoolifyServer.Container("coolify-db", [], mounts: [new(MountKind.Volume, "coolify-db", "/var/lib/postgresql/data")]));
        Add(CoolifyServer.Proxy() with { State = ContainerRunState.Exited });
        Add(CoolifyServer.Container(Id, managed, state: ContainerRunState.Exited, mounts: [new(MountKind.Volume, "old-data", "/var/lib/postgresql/data")]));
        Add(CoolifyServer.Container("db-1", new() { ["aethera.managed"] = "true", ["aethera.workload"] = id.ToString() }, networks: ["aethera-env-1", "coolify"]));
        Play();
        return (tenant, $"/api/v1/servers/{server.Id()}/coolify", server["name"]!.GetValue<string>(), id);
    }

    private async Task<Job> RunAsync(Tenant tenant, string path, object? body = null)
    {
        lock (_steps) _steps.Clear();
        var response = await tenant.Admin.PostAsync(path, body ?? new { });
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        var id = Guid.Parse((await response.ReadAsync()).Id());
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
    public async Task Containers_then_volumes_then_archives_each_with_its_own_yes()
    {
        var (tenant, path, name, service) = await ServerAsync();
        var confirm = "?confirm=" + Uri.EscapeDataString(name);
        var before = await tenant.Viewer.GetJsonAsync(path);
        Assert.Equal(("installed", "moved", 1, 700), (before["presence"]!.GetValue<string>(), before["resources"]![0]!["state"]!.GetValue<string>(), before["archives"]!.GetValue<int>(), before["archivesBytes"]!.GetValue<int>()));
        await (await tenant.Admin.PostAsync(path + "/remove", new { })).AssertProblemAsync(428, "confirmation.required");
        await (await tenant.Admin.PostAsync(path + "/volumes/remove" + confirm, new { volumes = new[] { "old-data" } })).AssertProblemAsync(409, "coolify.still_there");
        await (await tenant.Admin.PostAsync(path + "/archives/remove" + confirm, new { })).AssertProblemAsync(409, "coolify.still_there");
        Assert.Equal(HttpStatusCode.Forbidden, (await tenant.Developer.PostAsync(path + "/remove" + confirm, new { })).StatusCode);

        var job = await RunAsync(tenant, path + "/remove" + confirm);
        Assert.True(job.Status == JobStatus.Succeeded, job.ErrorJson);
        Assert.Equal(["container coolify", "container coolify-db", $"container {Id}", "container coolify-proxy", $"network {Id}", "disconnect db-1 coolify", "network coolify"], _steps);
        Assert.Equal(ContainerRunState.Running, _docker["db-1"].State);
        Assert.Equal(3, _volumes.Count); // not one volume
        await WithAsync(async db => Assert.Null((await db.Workloads.AsNoTracking().SingleAsync(w => w.Id == service)).FormerContainers));

        var left = await tenant.Viewer.GetJsonAsync(path);
        Assert.Equal("leftovers", left["presence"]!.GetValue<string>());
        Assert.Equal([("coolify-db", false), ("old-data", true)], left["volumes"]!.AsArray().Select(v => (v!["name"]!.GetValue<string>(), v["copied"]!.GetValue<bool>())).OrderBy(v => v));
        await (await tenant.Admin.PostAsync(path + "/archives/remove" + confirm, new { })).AssertProblemAsync(409, "coolify.volumes_first");
        // A volume that Coolify did not leave cannot be deleted this way, whoever asks.
        Assert.Contains(("/volumes", "unknown"), await (await tenant.Admin.PostAsync(path + "/volumes/remove" + confirm, new { volumes = new[] { "old-data", "precious" } })).ValidationErrorsAsync());
        await (await tenant.Admin.PostAsync(path + "/volumes/remove", new { volumes = new[] { "old-data" } })).AssertProblemAsync(428, "confirmation.required");

        // What was copied is only deleted; the last copy of anything else is archived first.
        job = await RunAsync(tenant, path + "/volumes/remove" + confirm, new { volumes = new[] { "old-data", "coolify-db" } });
        Assert.True(job.Status == JobStatus.Succeeded, job.ErrorJson);
        Assert.Equal(["archive coolify-db", "volume coolify-db", "volume old-data"], _steps);
        Assert.Equal(["precious"], _volumes);

        job = await RunAsync(tenant, path + "/archives/remove" + confirm);
        Assert.Equal((JobStatus.Succeeded, "archives 2"), (job.Status, Assert.Single(_steps)));
        Assert.Equal("none", (await tenant.Viewer.GetJsonAsync(path))["presence"]!.GetValue<string>());
        Assert.Equal(3, (await tenant.AuditAsync(action: "server.coolify_removal_requested")).Count);
    }

    [RequiresDatabaseFact]
    public async Task What_changed_after_the_question_stops_the_job_before_anything_is_removed()
    {
        var (tenant, path, name, _) = await ServerAsync();
        var confirm = "?confirm=" + Uri.EscapeDataString(name);
        _docker[Id] = _docker[Id] with { State = ContainerRunState.Running };
        await (await tenant.Admin.PostAsync(path + "/remove" + confirm, new { })).AssertProblemAsync(409, "coolify.in_use");

        // Stopped when asked, running when the job looks: the job decides.
        _docker[Id] = _docker[Id] with { State = ContainerRunState.Exited };
        var looks = 0;
        fixture.Transport.On<ContainerListCommand, IReadOnlyList<DockerContainer>>(_ =>
        {
            if (Interlocked.Increment(ref looks) == 2) _docker[Id] = _docker[Id] with { State = ContainerRunState.Running };
            return _docker.Values.ToList();
        });
        var job = await RunAsync(tenant, path + "/remove" + confirm);
        Assert.Equal((JobStatus.Failed, "coolify.blocked"), (job.Status, ErrorOf(job)));
        Assert.Empty(_steps);

        // Named, it goes. Its volume was not copied in this state, so it would be archived again before it is deleted.
        job = await RunAsync(tenant, path + "/remove" + confirm, new { discard = new[] { Id } });
        Assert.True(job.Status == JobStatus.Succeeded, job.ErrorJson);
        Assert.All((await tenant.Viewer.GetJsonAsync(path))["volumes"]!.AsArray(), v => Assert.False(v!["copied"]!.GetValue<bool>()));

        // A volume that somebody uses meanwhile stays, and so does every other one in the request.
        Add(CoolifyServer.Container("someone", [], mounts: [new(MountKind.Volume, "old-data", "/x")]));
        job = await RunAsync(tenant, path + "/volumes/remove" + confirm, new { volumes = new[] { "coolify-db", "old-data" } });
        Assert.Equal((JobStatus.Failed, "coolify.volume_in_use"), (job.Status, ErrorOf(job)));
        Assert.Empty(_steps);

        // An archive that cannot be written saves the volume.
        _docker.Remove("someone");
        fixture.Transport.Fail<BackupRunCommand, BackupRunOutcome>(CommandErrorCode.OutOfDisk, "no space left");
        job = await RunAsync(tenant, path + "/volumes/remove" + confirm, new { volumes = new[] { "old-data" } });
        Assert.Equal((JobStatus.Failed, "server.out_of_disk"), (job.Status, ErrorOf(job)));
        Assert.Contains("old-data", _volumes);
    }

    [RequiresDatabaseFact]
    public async Task Nothing_goes_while_the_proxy_serves()
    {
        var (tenant, path, name, _) = await ServerAsync();
        Add(CoolifyServer.Proxy());
        await (await tenant.Admin.PostAsync(path + "/remove?confirm=" + Uri.EscapeDataString(name), new { })).AssertProblemAsync(409, "coolify.blocked");
    }
}
