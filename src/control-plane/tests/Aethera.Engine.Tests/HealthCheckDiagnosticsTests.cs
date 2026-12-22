using System.Runtime.CompilerServices;
using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Engine.Deployments;

namespace Aethera.Engine.Tests;

/// <summary>Verifies that health-check failures diagnose crashed/crash-looping containers without leaking raw log lines.</summary>
public class HealthCheckDiagnosticsTests
{
    private static readonly Guid Server = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private const string ProbeDetail = "tcp connect failed: probe host \"t1apimongodb-01a28a61-1\" cannot be resolved";

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow { get; } = new(2026, 12, 22, 16, 0, 0, TimeSpan.Zero);
    }

    private sealed class DiagnosticTransport(
        Func<HealthProbeCommand, Task<CommandOutcome<HealthProbeOutcome>>> probe,
        Func<ContainerInspectCommand, Task<CommandOutcome<DockerContainer>>>? inspect = null,
        IReadOnlyList<string>? containerLogs = null,
        bool throwOnLogs = false) : IServerTransport
    {
        public List<string> Commands { get; } = [];
        public bool LogsRequested { get; private set; }
        public TransportKind Kind => TransportKind.Agent;
        public TransportCapabilities Capabilities => TransportCapabilities.AllAgent;

        public ValueTask<TransportStatus> GetStatusAsync(Guid serverId, CancellationToken ct) => ValueTask.FromResult(TransportStatus.Up(Kind));

        public async Task<CommandOutcome<TResult>> ExecuteAsync<TCommand, TResult>(Guid serverId, TCommand command, CommandOptions options, CancellationToken ct)
            where TCommand : IServerCommand<TResult>
        {
            Commands.Add(command.Name);
            var now = DateTimeOffset.UnixEpoch;
            if (command is HealthProbeCommand hp)
            {
                var outcome = await probe(hp);
                return (CommandOutcome<TResult>)(object)outcome;
            }

            if (command is ContainerInspectCommand ci && inspect is not null)
            {
                var outcome = await inspect(ci);
                return (CommandOutcome<TResult>)(object)outcome;
            }

            return new CommandOutcome<TResult>(CommandStatus.Failed, default, CommandErrorCode.Internal, "unexpected command", 1, now, now, false);
        }

        public async IAsyncEnumerable<LogEntry> StreamLogsAsync(Guid serverId, LogStreamRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            LogsRequested = true;
            if (throwOnLogs) throw new NotSupportedException("logs unavailable");
            var sequence = 0;
            foreach (var line in containerLogs ?? [])
                yield return new LogEntry(request.Container, ++sequence, DateTimeOffset.UnixEpoch, LogSource.Container, LogStream.Stderr, line + "\n");
            await Task.CompletedTask;
        }

        public IAsyncEnumerable<ServerEvent> SubscribeEventsAsync(Guid serverId, CancellationToken ct) => throw new NotSupportedException();
    }

    private static DockerContainer Container(ContainerRunState state, int exitCode = 0, bool oomKilled = false, int restartCount = 0, string image = "mongo:8.0") =>
        new("c-1", "t1apimongodb-01a28a61-1", image, "sha256:img", state, state.ToString(), ContainerHealthState.None,
            null, null, null, exitCode, oomKilled, restartCount, new Dictionary<string, string>(), [], [], [], null);

    private static CommandOutcome<HealthProbeOutcome> Unhealthy(int attempts = 10) =>
        new(CommandStatus.Succeeded, new HealthProbeOutcome(false, attempts, 0, TimeSpan.Zero, ProbeDetail, null), CommandErrorCode.None, null, 0, null, null, false);

    private static CommandOutcome<DockerContainer> Inspected(DockerContainer c) =>
        new(CommandStatus.Succeeded, c, CommandErrorCode.None, null, 0, null, null, false);

    private static (DeploymentRun Run, List<string> Log) NewRun(DiagnosticTransport transport, string image = "mongo:8.0", bool withWriteLog = true)
    {
        var clock = new FixedClock();
        var d = Deployment.Queue(Guid.NewGuid(), Guid.NewGuid(), Server, 1, DeploymentTrigger.Manual, clock.UtcNow);
        d.Start("{}", clock.UtcNow);
        var log = new List<string>();
        var plan = new DeploymentPlan
        {
            ServerId = Server,
            JobId = Guid.NewGuid(),
            Health = new TcpProbeTarget("t1apimongodb-01a28a61-1", 27017),
            WriteLog = withWriteLog ? (stream, line, _) => { lock (log) log.Add(line); return ValueTask.CompletedTask; } : null,
            Narrate = (line, _) => { lock (log) log.Add("[aethera] " + line); return ValueTask.CompletedTask; },
        };
        return (new DeploymentRun(d, plan, image, transport, clock, _ => Task.CompletedTask), log);
    }

    [Fact]
    public async Task Avx_crash_loop_log_with_restarting_exit_132_produces_avx_diagnosis_without_leaking_log_text()
    {
        const string secretMarker = "SECRET_MONGO_PASSWORD_SHOULD_NOT_LEAK_12345";
        var transport = new DiagnosticTransport(
            _ => Task.FromResult(Unhealthy()),
            _ => Task.FromResult(Inspected(Container(ContainerRunState.Restarting, exitCode: 132, restartCount: 5))),
            containerLogs:
            [
                $"init env MONGO_INITDB_ROOT_PASSWORD={secretMarker}",
                "WARNING: MongoDB 5.0+ requires a CPU with AVX support, and your current system does not appear to have that!",
                "Illegal instruction (core dumped)",
            ]);
        var (run, log) = NewRun(transport);

        var failure = await Assert.ThrowsAsync<DeploymentFailure>(() => run.HealthCheckAsync("t1apimongodb-01a28a61-1", default));

        Assert.Equal(DeploymentStep.HealthCheck, failure.Step);
        Assert.Equal(FailureCodes.HealthTimeout, failure.Code);
        Assert.NotNull(failure.InnerException);
        Assert.IsType<DeploymentFailure>(failure.InnerException);
        Assert.Contains("lacks AVX support", failure.Message);
        Assert.Contains("MongoDB 5.0+", failure.Message);
        Assert.Contains("MongoDB 4.4", failure.Message);
        Assert.Contains("exit code 132", failure.Message);
        Assert.Contains("restarted 5 times", failure.Message);
        Assert.Contains(ProbeDetail, failure.Message);
        Assert.DoesNotContain(secretMarker, failure.Message);
        Assert.DoesNotContain("Illegal instruction", failure.Message);
        Assert.Contains("WARNING: MongoDB 5.0+ requires a CPU with AVX support, and your current system does not appear to have that!", log);
    }

    [Fact]
    public async Task Avx_crash_loop_log_still_diagnoses_avx_when_inspect_fails()
    {
        var transport = new DiagnosticTransport(
            _ => Task.FromResult(Unhealthy()),
            _ => throw new ServerTransportException(TransportErrors.CommandFailed, "inspect boom"),
            containerLogs: ["MongoDB 5.0+ requires a CPU with AVX support"]);
        var (run, _) = NewRun(transport);

        var failure = await Assert.ThrowsAsync<DeploymentFailure>(() => run.HealthCheckAsync("t1apimongodb-01a28a61-1", default));

        Assert.Equal(DeploymentStep.HealthCheck, failure.Step);
        Assert.Equal(FailureCodes.HealthTimeout, failure.Code);
        Assert.Contains("lacks AVX support", failure.Message);
        Assert.DoesNotContain("exit code", failure.Message);
        Assert.DoesNotContain("inspect boom", failure.Message);
    }

    [Fact]
    public async Task Oom_killed_container_produces_oom_diagnosis()
    {
        var transport = new DiagnosticTransport(
            _ => Task.FromResult(Unhealthy()),
            _ => Task.FromResult(Inspected(Container(ContainerRunState.Exited, exitCode: 137, oomKilled: true))));
        var (run, _) = NewRun(transport);

        var failure = await Assert.ThrowsAsync<DeploymentFailure>(() => run.HealthCheckAsync("t1apimongodb-01a28a61-1", default));

        Assert.Equal(DeploymentStep.HealthCheck, failure.Step);
        Assert.Equal(FailureCodes.HealthTimeout, failure.Code);
        Assert.Contains("out of memory (OOM)", failure.Message);
        Assert.Contains("exit code 137", failure.Message);
        Assert.Contains(ProbeDetail, failure.Message);
    }

    [Fact]
    public async Task Exit_code_132_without_avx_log_produces_sigill_diagnosis()
    {
        var transport = new DiagnosticTransport(
            _ => Task.FromResult(Unhealthy()),
            _ => Task.FromResult(Inspected(Container(ContainerRunState.Restarting, exitCode: 132, restartCount: 3))),
            containerLogs: ["some unrelated startup line"]);
        var (run, _) = NewRun(transport);

        var failure = await Assert.ThrowsAsync<DeploymentFailure>(() => run.HealthCheckAsync("t1apimongodb-01a28a61-1", default));

        Assert.Equal(DeploymentStep.HealthCheck, failure.Step);
        Assert.Equal(FailureCodes.HealthTimeout, failure.Code);
        Assert.Contains("SIGILL", failure.Message);
        Assert.Contains("exit code 132", failure.Message);
        Assert.Contains("restarted 3 times", failure.Message);
        Assert.DoesNotContain("some unrelated startup line", failure.Message);
        Assert.Contains(ProbeDetail, failure.Message);
    }

    [Fact]
    public async Task Exited_container_reports_state_and_exit_code()
    {
        var transport = new DiagnosticTransport(
            _ => Task.FromResult(Unhealthy()),
            _ => Task.FromResult(Inspected(Container(ContainerRunState.Exited, exitCode: 1))));
        var (run, _) = NewRun(transport);

        var failure = await Assert.ThrowsAsync<DeploymentFailure>(() => run.HealthCheckAsync("t1apimongodb-01a28a61-1", default));

        Assert.Equal(DeploymentStep.HealthCheck, failure.Step);
        Assert.Equal(FailureCodes.HealthTimeout, failure.Code);
        Assert.Equal($"Container is exited (exit code 1). (Health check failed after 10 attempts: {ProbeDetail})", failure.Message);
    }

    [Fact]
    public async Task Restarting_container_reports_state_exit_code_and_restart_count()
    {
        var transport = new DiagnosticTransport(
            _ => Task.FromResult(Unhealthy()),
            _ => Task.FromResult(Inspected(Container(ContainerRunState.Restarting, exitCode: 2, restartCount: 4))));
        var (run, _) = NewRun(transport);

        var failure = await Assert.ThrowsAsync<DeploymentFailure>(() => run.HealthCheckAsync("t1apimongodb-01a28a61-1", default));

        Assert.Equal(DeploymentStep.HealthCheck, failure.Step);
        Assert.Equal(FailureCodes.HealthTimeout, failure.Code);
        Assert.Equal($"Container is restarting (exit code 2, restarted 4 times). (Health check failed after 10 attempts: {ProbeDetail})", failure.Message);
    }

    [Fact]
    public async Task Running_container_keeps_original_failure_unchanged()
    {
        var transport = new DiagnosticTransport(
            _ => Task.FromResult(Unhealthy()),
            _ => Task.FromResult(Inspected(Container(ContainerRunState.Running))));
        var (run, _) = NewRun(transport);

        var failure = await Assert.ThrowsAsync<DeploymentFailure>(() => run.HealthCheckAsync("t1apimongodb-01a28a61-1", default));

        Assert.Equal(DeploymentStep.HealthCheck, failure.Step);
        Assert.Equal(FailureCodes.HealthTimeout, failure.Code);
        Assert.Null(failure.InnerException);
        Assert.Equal($"Health check failed after 10 attempts: {ProbeDetail}", failure.Message);
    }

    [Fact]
    public async Task Server_unavailable_skips_log_copy_and_inspect_and_rethrows_unchanged()
    {
        var transport = new DiagnosticTransport(
            _ => throw new ServerTransportException(TransportErrors.AgentUnavailable, "agent disconnected"),
            _ => Task.FromResult(Inspected(Container(ContainerRunState.Exited, exitCode: 132))));
        var (run, log) = NewRun(transport);

        var failure = await Assert.ThrowsAsync<DeploymentFailure>(() => run.HealthCheckAsync("t1apimongodb-01a28a61-1", default));

        Assert.Equal(DeploymentStep.HealthCheck, failure.Step);
        Assert.Equal(FailureCodes.ServerUnavailable, failure.Code);
        Assert.Equal("agent disconnected", failure.Message);
        Assert.False(transport.LogsRequested);
        Assert.Equal(["health.probe"], transport.Commands);
        Assert.Empty(log);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancelled_token_skips_log_copy_and_inspect_and_rethrows_original_failure_unchanged(bool cancelBeforeProbe)
    {
        using var cts = new CancellationTokenSource();
        if (cancelBeforeProbe) cts.Cancel();
        var transport = new DiagnosticTransport(
            _ =>
            {
                if (!cancelBeforeProbe) cts.Cancel();
                return cancelBeforeProbe
                    ? Task.FromResult(Unhealthy())
                    : throw new ServerTransportException(TransportErrors.CommandFailed, "probe cancelled");
            },
            _ => Task.FromResult(Inspected(Container(ContainerRunState.Exited, exitCode: 132))));
        var (run, log) = NewRun(transport);

        var failure = await Assert.ThrowsAsync<DeploymentFailure>(() => run.HealthCheckAsync("t1apimongodb-01a28a61-1", cts.Token));

        Assert.Equal(DeploymentStep.HealthCheck, failure.Step);
        Assert.Equal(FailureCodes.HealthTimeout, failure.Code);
        if (cancelBeforeProbe)
        {
            Assert.Null(failure.InnerException);
            Assert.Equal($"Health check failed after 10 attempts: {ProbeDetail}", failure.Message);
        }
        else
        {
            Assert.IsType<ServerTransportException>(failure.InnerException);
            Assert.Equal("probe cancelled", failure.Message);
        }
        Assert.False(transport.LogsRequested);
        Assert.Equal(["health.probe"], transport.Commands);
        Assert.Empty(log);
    }

    [Fact]
    public async Task Null_write_log_still_reads_logs_for_avx_diagnosis_without_narrating_and_copy_logs_early_returns()
    {
        var transport = new DiagnosticTransport(
            _ => Task.FromResult(Unhealthy()),
            _ => Task.FromResult(Inspected(Container(ContainerRunState.Restarting, exitCode: 132, restartCount: 2))),
            containerLogs: ["WARNING: MongoDB 5.0+ requires a CPU with AVX support"]);
        var (run, log) = NewRun(transport, withWriteLog: false);

        var failure = await Assert.ThrowsAsync<DeploymentFailure>(() => run.HealthCheckAsync("t1apimongodb-01a28a61-1", default));

        Assert.Equal(DeploymentStep.HealthCheck, failure.Step);
        Assert.Equal(FailureCodes.HealthTimeout, failure.Code);
        Assert.Contains("lacks AVX support", failure.Message);
        Assert.Contains("exit code 132", failure.Message);
        Assert.Contains("restarted 2 times", failure.Message);
        Assert.True(transport.LogsRequested);
        Assert.Empty(log);

        var copyTransport = new DiagnosticTransport(
            _ => Task.FromResult(Unhealthy()),
            containerLogs: ["line"]);
        var (copyRun, copyLog) = NewRun(copyTransport, withWriteLog: false);

        await copyRun.CopyContainerLogsAsync("t1apimongodb-01a28a61-1");

        Assert.False(copyTransport.LogsRequested);
        Assert.Empty(copyLog);
    }

    [Theory]
    [InlineData("ghcr.io/example/my-service:1.2.3")]
    [InlineData("mongo-express:1.0")]
    [InlineData("registry.example.com:5000/mongo/helper:1.0")]
    public async Task Non_mongo_image_with_avx_log_produces_generic_avx_diagnosis(string image)
    {
        var transport = new DiagnosticTransport(
            _ => Task.FromResult(Unhealthy()),
            _ => Task.FromResult(Inspected(Container(ContainerRunState.Restarting, exitCode: 132, restartCount: 2, image: image))),
            containerLogs: ["FATAL: process requires a CPU with AVX support"]);
        var (run, _) = NewRun(transport, image: image);

        var failure = await Assert.ThrowsAsync<DeploymentFailure>(() => run.HealthCheckAsync("t1apimongodb-01a28a61-1", default));

        Assert.Equal(DeploymentStep.HealthCheck, failure.Step);
        Assert.Equal(FailureCodes.HealthTimeout, failure.Code);
        Assert.Equal(
            $"Container crashed because this server's CPU lacks AVX support, which this image requires (exit code 132, restarted 2 times). Enable AVX on the VM, use an image build that does not require AVX, or move this service to a server with AVX. (Health check failed after 10 attempts: {ProbeDetail})",
            failure.Message);
        Assert.DoesNotContain("MongoDB", failure.Message);
        Assert.DoesNotContain("4.4", failure.Message);
    }

    [Theory]
    [InlineData("mongo")]
    [InlineData("mongo:8.0")]
    [InlineData("docker.io/library/mongo:7.0")]
    [InlineData("registry.example.com:5000/mirror/mongo:8.0@sha256:deadbeef")]
    public async Task Mongo_image_variants_with_avx_log_produce_mongo_avx_diagnosis(string image)
    {
        var transport = new DiagnosticTransport(
            _ => Task.FromResult(Unhealthy()),
            _ => Task.FromResult(Inspected(Container(ContainerRunState.Restarting, exitCode: 132, restartCount: 2, image: image))),
            containerLogs: ["WARNING: MongoDB 5.0+ requires a CPU with AVX support"]);
        var (run, _) = NewRun(transport, image: image);

        var failure = await Assert.ThrowsAsync<DeploymentFailure>(() => run.HealthCheckAsync("t1apimongodb-01a28a61-1", default));

        Assert.Contains("MongoDB 5.0+", failure.Message);
        Assert.Contains("MongoDB 4.4", failure.Message);
    }
}
