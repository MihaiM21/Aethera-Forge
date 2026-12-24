using System.Text.Json;
using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Engine.Deployments;
using Aethera.Engine.Git;

namespace Aethera.Engine.Tests;

/// <summary>Pre- and post-deploy commands around the switch, and the watch paths of git pushes.</summary>
public class DeployHookTests
{
    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
    }

    private sealed class Transport(Func<object, object?> respond) : IServerTransport
    {
        public List<string> Commands { get; } = [];
        public List<(string Container, string Command)> Execs { get; } = [];
        public TransportKind Kind => TransportKind.Agent;
        public TransportCapabilities Capabilities => TransportCapabilities.AllAgent;
        public ValueTask<TransportStatus> GetStatusAsync(Guid serverId, CancellationToken ct) => ValueTask.FromResult(TransportStatus.Up(Kind));

        public Task<CommandOutcome<TResult>> ExecuteAsync<TCommand, TResult>(Guid serverId, TCommand command, CommandOptions options, CancellationToken ct)
            where TCommand : IServerCommand<TResult>
        {
            Commands.Add(command.Name);
            if (command is ContainerExecCommand exec) Execs.Add((exec.Container, exec.Argv[^1]));
            var now = DateTimeOffset.UnixEpoch;
            return Task.FromResult(respond(command) is TResult r
                ? new CommandOutcome<TResult>(CommandStatus.Succeeded, r, CommandErrorCode.None, null, 0, now, now, false)
                : new CommandOutcome<TResult>(CommandStatus.Failed, default, CommandErrorCode.NotFound, "boom", 1, now, now, false));
        }

        public IAsyncEnumerable<LogEntry> StreamLogsAsync(Guid serverId, LogStreamRequest request, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<ServerEvent> SubscribeEventsAsync(Guid serverId, CancellationToken ct) => throw new NotSupportedException();
    }

    private static DockerContainer Container(string id, ContainerRunState state) =>
        new(id, id, "i", "i", state, "", ContainerHealthState.None, null, null, null, 0, false, 0, new Dictionary<string, string>(), [], [], [], null);

    private static Func<object, object?> Docker(int preExit = 0, int postExit = 0, ContainerRunState oldState = ContainerRunState.Running) => command => command switch
    {
        ImagePullCommand => new ImagePulled("sha256:img", "sha256:dig", 1, [], false),
        NetworkCreateCommand n => new DockerNetwork("n1", n.NetworkName, "bridge", "local", false, true, false, [], new Dictionary<string, string>(), null, []),
        ContainerRemoveCommand => Unit.Value,
        ContainerStopCommand s => Container(s.Container, ContainerRunState.Exited),
        ContainerStartCommand s => Container(s.Container, ContainerRunState.Running),
        ContainerInspectCommand i => Container(i.Container, oldState),
        ContainerCreateCommand => new ContainerCreated("c-new", "app", ContainerRunState.Running, []),
        ContainerExecCommand e => new ContainerExecOutcome(e.Container == "c-old" ? preExit : postExit, "", false, TimeSpan.Zero),
        _ => null,
    };

    private static async Task<(Deployment, DeploymentPlan, Transport)> RunAsync(
        string strategy, Func<object, object?> docker, string? previous = "c-old")
    {
        var clock = new FixedClock();
        var d = Deployment.Queue(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, DeploymentTrigger.Manual, clock.UtcNow, strategy);
        d.Start("{}", clock.UtcNow);
        var plan = new DeploymentPlan
        {
            ServerId = d.ServerId, ImageReference = "nginx:latest", Container = new ContainerSpec("ignored", "app"), PreviousContainer = previous,
            Networks = ["aethera-proj"], Hooks = new DeployHooks("backup", "migrate"),
        };
        var transport = new Transport(docker);
        await new DeploymentRunner(transport, [new RecreateStrategy(), new LowDowntimeStrategy()], clock).RunAsync(d, plan, (_, _) => Task.CompletedTask, default);
        return (d, plan, transport);
    }

    [Theory]
    [InlineData(DeploymentStrategies.Recreate)]
    [InlineData(DeploymentStrategies.LowDowntime)]
    public async Task PreRunsInTheOldVersion_PostInTheNew(string strategy)
    {
        var (d, _, t) = await RunAsync(strategy, Docker());

        Assert.Equal(DeploymentStatus.Running, d.Status);
        Assert.Equal([("c-old", "backup"), ("c-new", "migrate")], t.Execs);
        Assert.True(t.Commands.IndexOf("container.exec") < t.Commands.IndexOf("container.create"));
    }

    [Theory]
    [InlineData(DeploymentStrategies.Recreate)]
    [InlineData(DeploymentStrategies.LowDowntime)]
    public async Task AFailingPreCommandChangesNothing(string strategy)
    {
        var (d, _, t) = await RunAsync(strategy, Docker(preExit: 1));

        Assert.Equal(FailureCodes.PreDeployFailed, d.FailureCode);
        Assert.DoesNotContain("container.create", t.Commands);
        Assert.DoesNotContain("container.stop", t.Commands);
    }

    [Theory]
    [InlineData(DeploymentStrategies.Recreate)]
    [InlineData(DeploymentStrategies.LowDowntime)]
    public async Task AFailingPostCommandFailsTheDeploymentAndKeepsTheOldVersion(string strategy)
    {
        var (d, plan, t) = await RunAsync(strategy, Docker(postExit: 2));

        Assert.Equal(DeploymentStatus.Failed, d.Status);
        Assert.Equal(FailureCodes.PostDeployFailed, d.FailureCode);
        Assert.Equal(DeploymentStep.Running, d.FailedStep);
        Assert.Contains("code 2", d.FailureReason);
        Assert.Contains("container.remove", t.Commands); // the new one
        if (strategy == DeploymentStrategies.Recreate) Assert.True(plan.PreviousRestored);
        else Assert.DoesNotContain("container.stop", t.Commands);
    }

    [Theory]
    [InlineData(ContainerRunState.Exited)]
    [InlineData(ContainerRunState.Restarting)]
    public async Task ACrashedVersionDoesNotBlockItsReplacement(ContainerRunState state)
    {
        var (d, _, t) = await RunAsync(DeploymentStrategies.Recreate, Docker(oldState: state));

        Assert.Equal(DeploymentStatus.Running, d.Status);
        Assert.Equal([("c-new", "migrate")], t.Execs);
    }

    [Fact]
    public async Task AFirstDeploymentRunsOnlyThePostCommand()
    {
        var (d, _, t) = await RunAsync(DeploymentStrategies.Recreate, Docker(), previous: null);

        Assert.Equal(DeploymentStatus.Running, d.Status);
        Assert.Equal([("c-new", "migrate")], t.Execs);
    }

    [Theory]
    [InlineData("apps/web", "apps/web/page.tsx", true)]
    [InlineData("apps/web", "apps/web2/page.tsx", false)]
    [InlineData("apps/web/**", "apps/web/a/b.ts", true)]
    [InlineData("apps/*", "apps/a/b.ts", true)]
    [InlineData("*.md", "docs/a.md", false)]
    [InlineData("**/*.md", "docs/a.md", true)]
    [InlineData("**/*.md", "a.md", true)]
    [InlineData("package.json", "package.json", true)]
    [InlineData("package.json", "apps/package.json", false)]
    [InlineData("src/**\n!src/**/*.md", "src/readme.md", false)]
    [InlineData("src/**\n!src/**/*.md", "src/a.ts", true)]
    [InlineData("!docs", "docs/a.md", false)]
    [InlineData("!docs", "src/a.ts", true)]
    [InlineData("", "anything", true)]
    public void WatchPaths(string patterns, string changed, bool deploys) =>
        Assert.Equal(deploys, WatchPathMatcher.Matches(WatchPathMatcher.Parse(patterns), [changed]));

    private static IReadOnlyList<string>? Changed(object payload) => new GitHubProvider().Parse(
        new Dictionary<string, string> { ["X-GitHub-Event"] = "push", ["X-GitHub-Delivery"] = "1" },
        JsonSerializer.SerializeToUtf8Bytes(payload))!.ChangedPaths;

    [Fact]
    public void APushListsItsFiles_AndSaysNothingWhenItCannotBeSure()
    {
        object[] commits = [new { added = new[] { "a" }, modified = new[] { "b" }, removed = Array.Empty<string>() }];

        Assert.Equal(["a", "b"], Changed(new { @ref = "refs/heads/main", before = "1111", commits })!.Order());
        Assert.Null(Changed(new { @ref = "refs/heads/main", forced = true, commits }));
        Assert.Null(Changed(new { @ref = "refs/heads/main", created = true, commits }));
        Assert.Null(Changed(new { @ref = "refs/heads/main", commits = Array.Empty<object>() }));
        Assert.Null(Changed(new { @ref = "refs/heads/main", total_commits_count = 25, commits }));
        Assert.Null(Changed(new { @ref = "refs/heads/main" }));
    }
}
