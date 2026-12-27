using Aethera.Domain;
using Aethera.Engine.Deployments;
using Aethera.Engine.Proxy;

namespace Aethera.Engine.Tests;

/// <summary>An imported workload keeps the host name it had, so connection strings that came along with it still work.</summary>
public sealed class FormerNameTests
{
    private static readonly Guid EnvironmentId = Guid.Parse("0198a000-0000-7000-8000-000000000002");

    private static DeploymentSnapshot Snapshot(string? former) => new()
    {
        WorkloadId = Guid.Parse("0198a000-0000-7000-8000-000000000001"), EnvironmentId = EnvironmentId, Slug = "db", SourceKind = ApplicationSourceKind.DockerImage,
        Image = new ImageSnapshot("postgres", "17-alpine", ImagePullPolicy.IfNotPresent, null), FormerName = former,
        Networks = [new NetworkEntry(DeploymentPlanBuilder.EnvironmentNetwork(EnvironmentId), false, ["db"]), new NetworkEntry("custom", false, ["x"])],
    };

    private static PlanContext Context() => new()
    {
        ServerId = Guid.NewGuid(), DeploymentId = Guid.NewGuid(), DeploymentNumber = 1, Proxy = new TraefikProxyProvider(), ResolveSecret = (_, _) => "s",
        ComposeServices = [new("web", "a", false, []), new("api", "b", false, [])],
    };

    [Fact]
    public void A_single_container_answers_to_it_in_the_environment_network_only()
    {
        var networks = DeploymentPlanBuilder.Build(Snapshot("nccww0ks"), Context()).Container!.Networks!;
        Assert.Equal(["db", "nccww0ks"], networks[0].Aliases);
        Assert.Equal(["x"], networks[1].Aliases);
        Assert.Equal(["db"], DeploymentPlanBuilder.Build(Snapshot(null), Context()).Container!.Networks![0].Aliases);
    }

    [Fact]
    public void Each_service_of_a_compose_project_answers_to_its_own()
    {
        var compose = Snapshot("grafuuid") with { SourceKind = ApplicationSourceKind.Compose, Image = null, Compose = new ComposeSnapshot("services:\n  web: {image: a}\n  api: {image: b}\n", null, null) };
        var file = DeploymentPlanBuilder.Build(compose, Context()).Compose!.OverrideFile!;
        Assert.Contains("web-grafuuid", file);
        Assert.Contains("api-grafuuid", file);
    }

    [Fact]
    public void Host_ports_of_a_compose_file_are_reset_for_every_service_only_when_asked()
    {
        var published = Snapshot(null) with { SourceKind = ApplicationSourceKind.Compose, Image = null, Compose = new ComposeSnapshot("services: {}", null, "docker-compose.yml"), Git = new GitSnapshot("https://x.test/a.git", "main", null, null) };
        Assert.DoesNotContain("ports", DeploymentPlanBuilder.Build(published, Context()).Compose!.OverrideFile!);
        var closed = DeploymentPlanBuilder.Build(published with { Compose = published.Compose! with { PublishPorts = false } }, Context()).Compose!.OverrideFile!;
        Assert.Equal(2, closed.Split("\"ports\":!reset []").Length - 1);
        Assert.True(DeploymentSnapshot.FromJson("""{"workloadId":"0198a000-0000-7000-8000-000000000001","environmentId":"0198a000-0000-7000-8000-000000000002","slug":"a","sourceKind":"compose","compose":{"content":"x"}}""").Compose!.PublishPorts);
    }

    [Fact]
    public void A_preview_leaves_it_to_the_application_it_previews()
    {
        var preview = Snapshot("nccww0ks") with { Preview = new PreviewSnapshot(Guid.NewGuid(), 7) };
        Assert.DoesNotContain("nccww0ks", DeploymentPlanBuilder.Build(preview, Context()).Container!.Networks![0].Aliases ?? []);
    }

    [Fact]
    public void Snapshots_of_earlier_deployments_still_read() =>
        Assert.Null(DeploymentSnapshot.FromJson(Snapshot(null).ToJson()).FormerName);
}
