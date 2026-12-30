using System.Text.Json;
using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Engine.Deployments;
using Aethera.Infrastructure.Agents.Jobs;
using Aethera.Infrastructure.Agents.Transport;
using Aethera.Infrastructure.Jobs;
using Aethera.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aethera.Api.Tests.Agents;

/// <summary>The scheduled cleanup on a server Aethera shares with something else: only what is known to be Aethera's goes.</summary>
[Collection(GatewayCollection.Name)]
public sealed class OwnLeftoversTests(GatewayFixture fixture)
{
    private static readonly DateTimeOffset Old = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Cutoff = Old.AddDays(30);
    private static readonly Dictionary<string, string> Built = new() { ["aethera.workload"] = Guid.NewGuid().ToString() };
    private static readonly Dictionary<string, string> Managed = new() { ["aethera.managed"] = "true" };

    private static readonly OwnThings Own = new(
        new HashSet<string> { "nginx:1.27", "ghcr.io/you/app@sha256:aa" }, new HashSet<string> { "shop:3" }, new HashSet<string> { "stack-0190f3c2" },
        ["ghcr.io/mihaim21/aethera-forge/control-plane", "ghcr.io/mihaim21/aethera-forge/agent"]);

    private static DockerImage Image(string id, string[] tags, Dictionary<string, string>? labels = null, DateTimeOffset? created = null, string[]? digests = null, int users = 0) =>
        new(id, tags, digests ?? [], 1000, created ?? Old, labels ?? [], "amd64", "linux", users);

    private static DockerContainer Container(
        string name, Dictionary<string, string>? labels = null, string image = "x:1", string imageId = "sha256:x", string? network = null, ContainerRunState state = ContainerRunState.Running) =>
        new(name, name, image, imageId, state, "", ContainerHealthState.None, null, null, null, 0, false, 0, labels ?? [], [], [],
            network is null ? [] : [new ContainerNetworkInfo(network, "", "", [])], null);

    private static DockerNetwork Network(string name, DateTimeOffset? created = null) => new(name, name, "bridge", "local", false, true, false, [], new Dictionary<string, string>(), created ?? Old, []);

    private static List<string> Removed(IReadOnlyList<DockerImage> images, params DockerContainer[] containers) =>
        OwnLeftovers.Images(images, containers, Own, Cutoff).SelectMany(i => i.Names).ToList();

    [Fact]
    public void Everything_that_is_not_known_to_be_Aetheras_stays()
    {
        Assert.Empty(Removed(
        [
            Image("sha256:1", ["a0exampleapplication0001_api:0123abcd"]), // what Coolify's rollback needs
            Image("sha256:2", ["a0exampleapplication0001-api:latest"], new() { ["com.docker.compose.project"] = "a0exampleapplication0001" }),
            Image("sha256:3", ["postgres:15-alpine"]),
            Image("sha256:4", []), // nobody knows whose build left it
            Image("sha256:5", ["<none>:<none>"], digests: ["redis@sha256:bb"]),
            Image("sha256:6", ["ghcr.io/mihaim21/aethera-forge/agent-of-somebody:1", "nginx:1.27-alpine"]),
        ]));
    }

    [Fact]
    public void Aetheras_own_unused_images_go()
    {
        Assert.Equal(["shop:1", "sha256:2", "stack-0190f3c2-api:latest", "nginx:1.27", "sha256:5", "ghcr.io/mihaim21/aethera-forge/agent:0.4.0", "aethera-aethera:latest"], Removed(
        [
            Image("sha256:1", ["shop:1"], Built),
            Image("sha256:2", ["<none>:<none>"], Built),
            Image("sha256:3", ["stack-0190f3c2-api:latest"], new() { ["com.docker.compose.project"] = "stack-0190f3c2" }),
            Image("sha256:4", ["nginx:1.27"]),
            Image("sha256:5", [], digests: ["ghcr.io/you/app@sha256:aa"]),
            Image("sha256:6", ["ghcr.io/mihaim21/aethera-forge/agent:0.4.0"]),
            Image("sha256:7", ["aethera-aethera:latest"], new() { ["com.docker.compose.project"] = "aethera" }),
        ]));
    }

    [Fact]
    public void An_own_image_stays_while_it_is_used_needed_or_new()
    {
        Assert.Empty(Removed(
            [
                Image("sha256:1", ["shop:1"], Built), Image("sha256:2", ["shop:2"], Built), Image("sha256:3", ["shop:3"], Built),
                Image("sha256:4", ["shop:4"], Built, Cutoff.AddHours(1)), Image("sha256:5", ["shop:5"], Built, users: 1),
            ],
            // A stopped container needs its image too, whoever it belongs to.
            Container("a", imageId: "sha256:1", state: ContainerRunState.Exited), Container("b", image: "shop:2", imageId: "")));
    }

    [Fact]
    public void Of_an_image_with_two_names_only_Aetheras_name_goes() =>
        Assert.Equal(["nginx:1.27"], Removed([Image("sha256:1", ["nginx:1.27", "a0exampleapplication0001:latest"])]));

    [Fact]
    public void Only_empty_environment_networks_go_and_none_a_stopped_container_needs()
    {
        var networks = OwnLeftovers.Networks(
            [Network("a0exampleapplication0001"), Network("coolify"), Network("aethera-proxy"), Network("aethera-env-1"), Network("aethera-env-2"), Network("aethera-env-3", Cutoff.AddHours(1))],
            [Container("stopped", Managed, network: "aethera-env-2", state: ContainerRunState.Exited)], Cutoff);
        Assert.Equal(["aethera-env-1"], networks.Select(n => n.Name));
    }

    [Fact]
    public void Aetheras_own_containers_are_no_others()
    {
        var other = Container("coolify", new() { ["com.docker.compose.project"] = "source" }, state: ContainerRunState.Exited);
        Assert.Equal([other], OwnLeftovers.Others([Container("traefik", Managed), Container("aethera-postgres-1", new() { ["com.docker.compose.project"] = "aethera" }), other]));
    }

    // ---- the job ------------------------------------------------------------------------------------------------------------------------

    private sealed class NoFallback : ISshFallbackPolicy
    {
        public ValueTask<bool> AllowsFallbackAsync(Guid serverId, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }

    /// <summary>The services of the fixture, with a transport that only records.</summary>
    private sealed class WithTransport(IServiceProvider inner, IServerTransportResolver resolver) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(IServerTransportResolver) ? resolver : inner.GetService(serviceType);
    }

    private async Task<(FakeServerTransport Transport, string Log)> RunAsync(bool scheduled, bool shared, Func<Guid, Guid, Task<IReadOnlyList<DockerImage>>>? images = null)
    {
        var (org, serverId) = await fixture.SeedServerAsync();
        var listed = images is null ? [] : await images(org, serverId);
        var transport = new FakeServerTransport()
            .On<ContainerListCommand, IReadOnlyList<DockerContainer>>(shared ? [Container("traefik", Managed), Container("/coolify")] : [Container("traefik", Managed)])
            .On<ImageListCommand, IReadOnlyList<DockerImage>>(listed)
            .On<NetworkListCommand, IReadOnlyList<DockerNetwork>>([Network("aethera-env-1"), Network("a0exampleapplication0001")])
            .On<ImageRemoveCommand, Unit>(Unit.Value).On<NetworkRemoveCommand, Unit>(Unit.Value)
            .On<SystemPruneCommand, PruneOutcome>(new PruneOutcome([], 0));
        await using var scope = fixture.Services.CreateAsyncScope();
        var resolver = new ServerTransportResolver([transport], new NoFallback(), fixture.Get<IServiceScopeFactory>());
        var payload = new ServerPrunePayload
        {
            ServerId = serverId, DanglingImages = true, UnusedImages = true, UnusedNetworks = true, BuildCache = true, OlderThanHours = 168, Scheduled = scheduled,
        };
        var log = new Lines();
        var job = new Job { Type = "server.prune", OrganizationId = org, PayloadJson = JsonSerializer.Serialize(payload, JsonSerializerOptions.Web) };
        await new ServerPruneJobHandler().ExecuteAsync(new JobContext(job, new WithTransport(scope.ServiceProvider, resolver), log, new SecretRedactor(), default), default);
        return (transport, string.Join('\n', log.Written));
    }

    private sealed class Lines : ILogSink
    {
        public List<string> Written { get; } = [];
        public string StreamId => "job:test";
        public ValueTask WriteAsync(Domain.LogStream stream, string line, CancellationToken cancellationToken = default) { Written.Add(line); return ValueTask.CompletedTask; }
        public ValueTask WriteSystemAsync(string line, CancellationToken cancellationToken = default) { Written.Add(line); return ValueTask.CompletedTask; }
        public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [RequiresDatabaseFact]
    public async Task Next_to_Coolify_the_schedule_removes_only_what_this_installation_deployed()
    {
        var (transport, log) = await RunAsync(scheduled: true, shared: true, async (org, serverId) => await fixture.WithDbAsync(async db =>
        {
            var project = new Project { OrganizationId = org, Name = "P", Slug = "p-" + Guid.NewGuid().ToString("N")[..6] };
            var environment = new ProjectEnvironment { Project = project, Name = "production", Slug = "production" };
            var app = new Application { Environment = environment, ServerId = serverId, Name = "Shop", Slug = "shop" };
            db.AddRange(project, environment, app);
            await db.SaveChangesAsync();
            foreach (var tag in new[] { "whoami:1", "whoami:2" })
            {
                var deployment = Deployment.Queue(app.Id, app.EnvironmentId, serverId, app.AllocateDeploymentNumber(), DeploymentTrigger.Manual, Old);
                deployment.ImageRef = tag;
                db.Add(deployment);
            }

            await db.SaveChangesAsync();
            await db.Deployments.Where(d => d.WorkloadId == app.Id && d.ImageRef == "whoami:2").ExecuteUpdateAsync(s => s.SetProperty(d => d.IsRollbackPoint, true));
            return (IReadOnlyList<DockerImage>)
            [
                Image("sha256:1", ["whoami:1"]), Image("sha256:2", ["whoami:2"]), Image("sha256:3", ["a0exampleapplication0001_api:0123abcd"]),
                Image("sha256:4", ["shop-api:latest"], new() { ["com.docker.compose.project"] = DeploymentPlanBuilder.ComposeProjectName("shop", app.Id) }),
                Image("sha256:5", ["ghcr.io/mihaim21/aethera-forge/updater:0.1.0"]),
            ];
        }));

        Assert.Equal(["whoami:1", "shop-api:latest", "ghcr.io/mihaim21/aethera-forge/updater:0.1.0"], transport.Received<ImageRemoveCommand>().Select(c => c.Image));
        Assert.All(transport.Received<ImageRemoveCommand>(), c => Assert.False(c.Force));
        Assert.Equal(["aethera-env-1"], transport.Received<NetworkRemoveCommand>().Select(c => c.Network));
        Assert.Empty(transport.Received<SystemPruneCommand>()); // nor the build cache, which Coolify's builds share
        Assert.Contains("(coolify)", log);
        Assert.Contains("Removed 4 object(s), reclaimed 3000 bytes.", log);
    }

    [RequiresDatabaseFact]
    public async Task On_a_server_of_its_own_and_when_somebody_chose_the_scopes_it_prunes_as_before()
    {
        foreach (var (scheduled, shared) in new[] { (true, false), (false, true) })
        {
            var (transport, _) = await RunAsync(scheduled, shared);
            var prune = Assert.Single(transport.Received<SystemPruneCommand>());
            Assert.True(prune is { UnusedImages: true, UnusedNetworks: true, BuildCache: true, Volumes: false, StoppedContainers: false });
            Assert.Empty(transport.Received<ImageRemoveCommand>());
        }
    }
}
