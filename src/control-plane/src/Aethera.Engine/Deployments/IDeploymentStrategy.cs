using Aethera.Domain;
using Aethera.Domain.Transport;

namespace Aethera.Engine.Deployments;

/// <summary>Services a strategy gets while it runs steps Network..HealthCheck of the pipeline.</summary>
public sealed class DeploymentRun(
    Deployment deployment, DeploymentPlan plan, string image, IServerTransport transport, IClock clock, Func<CancellationToken, Task> checkpoint,
    string? strategyNote = null)
{
    public Deployment Deployment { get; } = deployment;
    public DeploymentPlan Plan { get; } = plan;

    /// <summary>Why the strategy that runs is not the one the workload asked for (<see cref="DeploymentRunner.ChooseStrategy"/>); recorded on the Container step.</summary>
    public string? StrategyNote { get; } = strategyNote;

    /// <summary>The details recorded when the Container step succeeds: the container, and the strategy note when there is one.</summary>
    public string ContainerStepDetails(string containerId, string? name = null) =>
        System.Text.Json.JsonSerializer.Serialize(new { containerId, name, strategyNote = StrategyNote },
            new System.Text.Json.JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

    /// <summary>
    /// Stops <paramref name="container"/> gracefully (SIGTERM, then SIGKILL after <see cref="DeploymentPlan.StopTimeout"/>) and removes it. A stop that fails
    /// for any reason but an unreachable server (it is not running, it is already gone) falls back to a forced removal; the removal is idempotent.
    /// </summary>
    public async Task StopAndRemoveAsync(string container, string operation, CancellationToken ct)
    {
        var stopped = true;
        try
        {
            await ExecuteAsync<ContainerStopCommand, DockerContainer>(
                new ContainerStopCommand(container, Plan.StopTimeout), $"{operation}.stop", DeploymentStep.Container, FailureCodes.ContainerFailed, ct);
        }
        catch (DeploymentFailure f) when (f.Code != FailureCodes.ServerUnavailable && !ct.IsCancellationRequested)
        {
            stopped = false;
        }

        await ExecuteAsync<ContainerRemoveCommand, Unit>(
            new ContainerRemoveCommand(container, Force: !stopped), operation, DeploymentStep.Container, FailureCodes.ContainerFailed, ct);
    }

    /// <summary>
    /// The pre-deploy command, in the version that is running now. Skipped on a first deployment and when that container is not running: a
    /// version that crashed must not block its own replacement.
    /// </summary>
    public async Task RunPreDeployAsync(string? previous, CancellationToken ct)
    {
        if (Plan.Hooks?.PreDeploy is not { } command) return;
        var running = false;
        if (previous is { Length: > 0 })
        {
            try
            {
                var container = await ExecuteAsync<ContainerInspectCommand, DockerContainer>(
                    new ContainerInspectCommand(previous), "hook.pre.inspect", DeploymentStep.Container, FailureCodes.PreDeployFailed, ct);
                running = container.State == ContainerRunState.Running;
            }
            catch (DeploymentFailure f) when (f.Code != FailureCodes.ServerUnavailable)
            {
                // The container is gone.
            }
        }

        if (!running)
        {
            await NarrateAsync("The pre-deploy command was skipped: no version is running to run it in.");
            return;
        }

        await RunHookAsync(previous!, command, "pre-deploy", DeploymentStep.Container, FailureCodes.PreDeployFailed, ct);
    }

    /// <summary>The post-deploy command, in the new version. A failure is reported at the Running step: the deployment does not go live.</summary>
    public async Task RunPostDeployAsync(string container, CancellationToken ct)
    {
        if (Plan.Hooks?.PostDeploy is { } command)
            await RunHookAsync(container, command, "post-deploy", DeploymentStep.Running, FailureCodes.PostDeployFailed, ct);
    }

    private async Task RunHookAsync(string container, string command, string kind, DeploymentStep step, string failureCode, CancellationToken ct)
    {
        await NarrateAsync($"Running the {kind} command: {command}");
        var outcome = await ExecuteAsync<ContainerExecCommand, ContainerExecOutcome>(
            new ContainerExecCommand(container, ["sh", "-c", command], OutputTailBytes: 4096), $"hook.{kind}", step, failureCode, ct);
        if (outcome.ExitCode != 0)
            throw new DeploymentFailure(step, failureCode, $"The {kind} command exited with code {outcome.ExitCode}.");
        await NarrateAsync($"The {kind} command succeeded.");
    }

    /// <summary>Lines of a failed container's output copied into the deployment's log.</summary>
    public const int FailureLogLines = 100;

    /// <summary>
    /// Runs the HealthCheck step against <paramref name="container"/> (skipped when the plan has no probe). A failure copies the container's last
    /// lines of output into the deployment's log before it is thrown: why it did not come up is usually there.
    /// </summary>
    public async Task HealthCheckAsync(string container, CancellationToken ct)
    {
        var target = Plan.HealthFor?.Invoke(container) ?? Plan.Health;
        if (target is null)
        {
            Deployment.SkipStep(DeploymentStep.HealthCheck, Clock.UtcNow);
            return;
        }

        Deployment.BeginStep(DeploymentStep.HealthCheck, Clock.UtcNow);
        try
        {
            var probe = await ExecuteAsync<HealthProbeCommand, HealthProbeOutcome>(
                new HealthProbeCommand(target, Plan.HealthTimeout, Plan.HealthInterval, Plan.HealthRetries, Plan.HealthStartPeriod, Plan.HealthSuccessThreshold),
                "health", DeploymentStep.HealthCheck, FailureCodes.HealthTimeout, ct);
            Deployment.HealthCheckResultJson = System.Text.Json.JsonSerializer.Serialize(new { probe.Healthy, probe.Attempts, probe.HttpStatus, probe.Detail });
            if (!probe.Healthy)
                throw new DeploymentFailure(DeploymentStep.HealthCheck, FailureCodes.HealthTimeout,
                    $"Health check failed after {probe.Attempts} attempts: {probe.Detail}");
        }
        catch (DeploymentFailure f) when (f.Code != FailureCodes.ServerUnavailable && !ct.IsCancellationRequested)
        {
            var logLines = await ReadAndCopyContainerLogsAsync(container);
            var inspected = await TryInspectContainerAsync(container);
            throw DiagnoseHealthFailure(f, inspected, logLines, Image);
        }

        Deployment.CompleteStep(DeploymentStep.HealthCheck, Clock.UtcNow);
    }

    /// <summary>
    /// Best effort: the last <see cref="FailureLogLines"/> lines of the container's output, into the deployment's log. <paramref name="service"/> names
    /// the compose service the container belongs to.
    /// </summary>
    public async Task CopyContainerLogsAsync(string container, string? service = null)
    {
        if (Plan.WriteLog is null) return;
        await ReadAndCopyContainerLogsAsync(container, service);
    }

    private async Task<IReadOnlyList<string>> ReadAndCopyContainerLogsAsync(string container, string? service = null)
    {
        var whose = service is null ? "the container" : $"service {service}";
        var write = Plan.WriteLog;
        var captured = new Queue<string>(FailureLogLines);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var any = false;
            await foreach (var entry in transport.StreamLogsAsync(Plan.ServerId, new LogStreamRequest(container, Follow: false, Since: null, Tail: FailureLogLines), cts.Token))
            {
                if (!any && write is not null) await NarrateAsync($"The last {FailureLogLines} lines of the output of {whose}:");
                any = true;
                if (entry.Text.Length == 0) continue;
                var line = entry.Text.TrimEnd('\n');
                if (captured.Count >= FailureLogLines) captured.Dequeue();
                captured.Enqueue(line);
                if (write is not null) await write(entry.Stream, line, cts.Token);
            }

            if (!any && write is not null) await NarrateAsync(service is null ? "The container wrote no output." : $"Service {service} wrote no output.");
        }
        catch (Exception e) when (e is ServerTransportException or OperationCanceledException or InvalidOperationException or NotSupportedException)
        {
            if (write is not null) await NarrateAsync($"The output of {whose} could not be read.");
        }

        return [.. captured];
    }

    private async Task<DockerContainer?> TryInspectContainerAsync(string container)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var options = new CommandOptions
            {
                IdempotencyKey = $"{Plan.JobId?.ToString() ?? Deployment.Id.ToString()}:health.inspect:0",
                JobId = Plan.JobId,
                OrganizationId = Plan.OrganizationId,
            };
            var outcome = await transport.ExecuteAsync<ContainerInspectCommand, DockerContainer>(
                Plan.ServerId, new ContainerInspectCommand(container), options, cts.Token);
            return outcome.Succeeded ? outcome.Result : null;
        }
        catch (Exception e) when (e is ServerTransportException or OperationCanceledException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Replaces a generic health-check timeout with a clearer diagnosis from the container's state and logs, without including raw log lines.
    /// </summary>
    internal static DeploymentFailure DiagnoseHealthFailure(
        DeploymentFailure failure, DockerContainer? container, IReadOnlyList<string> logLines, string? image = null)
    {
        var restarts = container is { RestartCount: > 0 }
            ? $"restarted {container.RestartCount} {(container.RestartCount == 1 ? "time" : "times")}"
            : null;
        var restartSuffix = restarts is null ? "" : $", {restarts}";
        var restartDetail = restarts is null ? "" : $" ({restarts})";
        var includeExit = container is { ExitCode: not 0 } or { State: ContainerRunState.Exited or ContainerRunState.Dead };
        var exitDetail = container is null
            ? ""
            : (includeExit, restarts) switch
            {
                (true, not null) => $" (exit code {container.ExitCode}, {restarts})",
                (true, null) => $" (exit code {container.ExitCode})",
                (false, not null) => $" ({restarts})",
                (false, null) => "",
            };

        string? message = null;
        if (logLines.Any(line => line.Contains("requires a CPU with AVX support", StringComparison.OrdinalIgnoreCase)))
        {
            message = IsMongoImage(image)
                ? $"Container crashed because this server's CPU lacks AVX support, which MongoDB 5.0+ requires{exitDetail}. Use MongoDB 4.4 only as a temporary fallback (end of life upstream), enable AVX on the VM, or move this service to a server with AVX. ({failure.Message})"
                : $"Container crashed because this server's CPU lacks AVX support, which this image requires{exitDetail}. Enable AVX on the VM, use an image build that does not require AVX, or move this service to a server with AVX. ({failure.Message})";
        }
        else if (container?.OomKilled == true)
        {
            message = $"Container was killed because it ran out of memory (OOM){exitDetail}. ({failure.Message})";
        }
        else if (container?.ExitCode == 132)
        {
            message = $"Container exited with signal SIGILL (exit code 132: illegal instruction; the image may require CPU instructions this server lacks){restartDetail}. ({failure.Message})";
        }
        else if (container is { State: ContainerRunState.Exited or ContainerRunState.Dead or ContainerRunState.Restarting })
        {
            message = $"Container is {container.State.ToString().ToLowerInvariant()} (exit code {container.ExitCode}{restartSuffix}). ({failure.Message})";
        }

        return message is null ? failure : new DeploymentFailure(failure.Step, failure.Code, message, failure);
    }

    private static bool IsMongoImage(string? image)
    {
        if (string.IsNullOrWhiteSpace(image)) return false;
        var value = image.Trim();
        var digestIndex = value.IndexOf('@');
        if (digestIndex >= 0) value = value[..digestIndex];
        var slashIndex = value.LastIndexOf('/');
        var lastSegment = slashIndex >= 0 ? value[(slashIndex + 1)..] : value;
        var tagIndex = lastSegment.IndexOf(':');
        var name = tagIndex >= 0 ? lastSegment[..tagIndex] : lastSegment;
        return string.Equals(name, "mongo", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Control-plane narration in the deployment's log; never fails the deployment.</summary>
    public async Task NarrateAsync(string line)
    {
        if (Plan.Narrate is null) return;
        try
        {
            await Plan.Narrate(line, CancellationToken.None);
        }
        catch (Exception)
        {
            // Logging is a convenience here.
        }
    }

    /// <summary>Removes a container that did not make it, ignoring every error: the deployment already failed for a more useful reason.</summary>
    public async Task TryRemoveAsync(string container, string operation)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await ExecuteAsync<ContainerRemoveCommand, Unit>(
                new ContainerRemoveCommand(container, Force: true), operation, DeploymentStep.Container, FailureCodes.ContainerFailed, cts.Token);
        }
        catch (Exception)
        {
            // Best effort.
        }
    }

    /// <summary>The image to run: the build's tag or the pulled reference.</summary>
    public string Image { get; } = image;

    public IClock Clock { get; } = clock;

    /// <summary>Persists the deployment (step rows are the resume checkpoint).</summary>
    public Task SaveAsync(CancellationToken ct) => checkpoint(ct);

    /// <summary>
    /// Runs one typed command; transport failures and failed commands become a <see cref="DeploymentFailure"/> at <paramref name="step"/>.
    /// <paramref name="serverId"/> is the server it runs on: the plan's server unless the build runs elsewhere (ADR 0012).
    /// </summary>
    public async Task<TResult> ExecuteAsync<TCommand, TResult>(
        TCommand command, string operation, DeploymentStep step, string failureCode, CancellationToken ct, Guid? serverId = null)
        where TCommand : IServerCommand<TResult>
    {
        // An image build writes to its own stream (build:<build id>, the deployment's Build log). Everything else the agent prints (compose
        // build and up, pulls) is copied live into the deployment's log, where the reason of a failure is read.
        var build = command is BuildImageCommand;
        var options = new CommandOptions
        {
            IdempotencyKey = $"{Plan.JobId?.ToString() ?? Deployment.Id.ToString()}:{operation}:0",
            JobId = Plan.JobId,
            OrganizationId = Plan.OrganizationId,
            OnLog = build ? Plan.OnLog : CopyToLog(Plan.OnLog),
            LogStreamId = build ? null : $"deploy:{Deployment.Id}",
        };
        try
        {
            var outcome = await transport.ExecuteAsync<TCommand, TResult>(serverId ?? Plan.ServerId, command, options, ct);
            return outcome.EnsureSucceeded();
        }
        catch (ServerTransportException e)
        {
            throw new DeploymentFailure(step, e.Transient ? FailureCodes.ServerUnavailable : failureCode, e.Message, e);
        }
    }

    /// <summary>A command's output, line by line into the deployment's log (the sink redacts and never blocks), then to <paramref name="inner"/>.</summary>
    private Action<LogEntry>? CopyToLog(Action<LogEntry>? inner)
    {
        if (Plan.WriteLog is not { } write) return inner;
        return entry =>
        {
            inner?.Invoke(entry);
            if (entry.Text.Length == 0) return;
            var pending = write(entry.Stream, entry.Text.TrimEnd('\n'), CancellationToken.None);
            if (!pending.IsCompletedSuccessfully) _ = pending.AsTask();
        };
    }
}

/// <summary>
/// Runs steps Network, Container, Domain and HealthCheck for one deployment (ADR 0004). Implementations record each step on the
/// <see cref="Deployment"/> and throw <see cref="DeploymentFailure"/>; the runner turns that into a failed deployment.
/// </summary>
public interface IDeploymentStrategy
{
    /// <summary>One of <see cref="DeploymentStrategies"/>.</summary>
    string Name { get; }

    /// <summary>Returns the container ids of the new deployment.</summary>
    Task<IReadOnlyList<string>> ExecuteAsync(DeploymentRun run, CancellationToken cancellationToken);
}
