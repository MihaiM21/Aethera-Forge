namespace Aethera.Domain;

public enum DesiredState
{
    Running = 0,
    Stopped = 1,
}

/// <summary>
/// Observed state of the workload itself - the "application unavailable" axis (spec section 44, ADR 0002). It is only
/// meaningful when the server, agent and Docker axes are healthy; otherwise the API reports it as unknown (blocked by layer).
/// </summary>
public enum WorkloadStatus
{
    Unknown = 0,
    NotDeployed = 1,
    Deploying = 2,
    Running = 3,
    Unhealthy = 4,
    Stopped = 5,
    Failed = 6,
}

public enum RestartPolicy
{
    No = 0,
    Always = 1,
    OnFailure = 2,
    UnlessStopped = 3,
}

public enum PortProtocol
{
    Tcp = 0,
    Udp = 1,
}

public enum HealthCheckType
{
    None = 0,
    Http = 1,
    Tcp = 2,
    Container = 3,
}

/// <summary>Well-known deployment strategy names; the column is a free string so new strategies need no migration.</summary>
public static class DeploymentStrategies
{
    public const string Recreate = "recreate";
    public const string LowDowntime = "low-downtime";
}

public class HealthCheckConfig
{
    public HealthCheckType Type { get; set; } = HealthCheckType.None;
    public string? Path { get; set; }
    public int? Port { get; set; }

    // A slow start (a JVM, migrations at boot, a framework that compiles on first run) still passes: 30 s of grace, then 10 probes 5 s apart.
    public int IntervalSeconds { get; set; } = 5;
    public int TimeoutSeconds { get; set; } = 5;
    public int Retries { get; set; } = 10;
    public int StartPeriodSeconds { get; set; } = 30;
}

/// <summary>
/// How a workload fares when the server is short of CPU or memory (ADR 0012): High doubles its CPU shares and protects it from the OOM killer
/// (<c>oom_score_adj</c> -500), Low halves them and makes it the first to go (500).
/// </summary>
public enum WorkloadPriority
{
    Normal = 0,
    High = 1,
    Low = 2,
}

/// <summary>Runtime settings shared by applications and services (stored as columns of the workload row).</summary>
public class RuntimeConfig
{
    public RestartPolicy RestartPolicy { get; set; } = RestartPolicy.UnlessStopped;
    /// <summary>Low-downtime (the old container serves until the new one is healthy) unless the workload cannot run twice (ADR 0011).</summary>
    public string DeploymentStrategy { get; set; } = DeploymentStrategies.LowDowntime;

    /// <summary>CPU cores (fractional allowed, e.g. 0.5).</summary>
    public double? CpuLimit { get; set; }
    public double? CpuReservation { get; set; }
    public long? MemoryLimitBytes { get; set; }
    public long? MemoryReservationBytes { get; set; }
    public int? PidsLimit { get; set; }
    public WorkloadPriority Priority { get; set; } = WorkloadPriority.Normal;

    public HealthCheckConfig HealthCheck { get; set; } = new();
}

/// <summary>Pull request preview deployments of an application (ADR 0012); stored as columns of the workload row.</summary>
public class PreviewConfig
{
    public const int DefaultMaxActive = 10;

    public bool Enabled { get; set; }

    /// <summary>Preview pull requests opened from forks. Off by default: their code would run with the application's secrets.</summary>
    public bool AllowForks { get; set; }

    /// <summary>
    /// Previews of the repository's own branches also get the application's secret variables and join the environment's networks, so they can
    /// reach its databases. Off by default: unreviewed code would run next to production. Never applies to forks.
    /// </summary>
    public bool ShareProduction { get; set; }

    /// <summary>Server the previews run on; null = the application's server.</summary>
    public Guid? ServerId { get; set; }

    /// <summary>Previews running at once; further pull requests are recorded but not deployed. Null = <see cref="DefaultMaxActive"/>.</summary>
    public int? MaxActive { get; set; }
}

/// <summary>
/// Anything the engine can deploy and run on a server: an <see cref="Application"/> or a <see cref="Service"/>.
/// Mapped table-per-hierarchy (single <c>workloads</c> table).
/// </summary>
public abstract class Workload : SoftDeletableEntity
{
    /// <summary>
    /// Containers and compose projects are named after the slug and the first 8 digits of the id. In a UUIDv7 those are the time, the same for
    /// everything that is created within a minute (an import), so two workloads of one name in two environments would replace each other.
    /// </summary>
    protected Workload() => Id = Guid.NewGuid();

    public Guid EnvironmentId { get; set; }
    public ProjectEnvironment Environment { get; set; } = null!;
    public Guid ServerId { get; set; }
    public Server Server { get; set; } = null!;
    public required string Name { get; set; }
    public required string Slug { get; set; }
    public string? Description { get; set; }

    public DesiredState DesiredState { get; set; } = DesiredState.Running;
    public WorkloadStatus Status { get; set; } = WorkloadStatus.Unknown;
    public DateTimeOffset? StatusChangedAt { get; set; }

    /// <summary>Last time the status was actually observed (staleness indicator).</summary>
    public DateTimeOffset? StatusObservedAt { get; set; }

    /// <summary>Why the status is what it is, e.g. "container exited (OOMKilled)".</summary>
    public string? StatusReason { get; set; }

    /// <summary>The deployment currently serving traffic, if any.</summary>
    public Guid? CurrentDeploymentId { get; set; }

    /// <summary>Last allocated per-workload deployment number. Bump via <see cref="AllocateDeploymentNumber"/>.</summary>
    public int DeploymentSequence { get; private set; }

    public RuntimeConfig Runtime { get; set; } = new();

    /// <summary>Extra container labels (e.g. Traefik middlewares), merged over the generated ones. Administrators only (ADR 0010).</summary>
    public Dictionary<string, string> CustomLabels { get; set; } = [];

    public List<WorkloadPort> Ports { get; set; } = [];
    public List<EnvironmentVariable> EnvironmentVariables { get; set; } = [];
    public List<Volume> Volumes { get; set; } = [];
    public List<WorkloadDomain> Domains { get; set; } = [];
    public List<WorkloadNetwork> Networks { get; set; } = [];

    /// <summary>An automatic domain was created (or deliberately skipped) once: deleting it never brings it back (ADR 0011).</summary>
    public bool AutoDomainAssigned { get; set; }

    /// <summary>The platform it was imported from (<c>coolify</c>), null for everything made here.</summary>
    public string? ImportedFrom { get; set; }

    /// <summary>
    /// Its identifier there. Other workloads that came along still use it as a host name, so it stays a DNS alias in the environment's network
    /// (<c>&lt;id&gt;</c>, or <c>&lt;service&gt;-&lt;id&gt;</c> for the services of a compose project), and importing it again is refused.
    /// </summary>
    public string? ImportedId { get; set; }

    /// <summary>When the data of its copy there was copied here (ADR 0020). From then on this one owns the data and the former host name.</summary>
    public DateTimeOffset? DataMovedAt { get; set; }

    /// <summary>
    /// The containers of that copy a move of the data stopped, to be started again on the way back. Set without <see cref="DataMovedAt"/>, the move
    /// is under way or stopped half way.
    /// </summary>
    public List<string>? FormerContainers { get; set; }

    /// <summary>
    /// Returns the next sequential deployment number. Concurrent allocations are rejected by the
    /// <c>xmin</c> concurrency token and by the unique (workload, number) index on deployments.
    /// </summary>
    public int AllocateDeploymentNumber() => ++DeploymentSequence;
}

public enum ApplicationSourceKind
{
    Git = 0,
    DockerImage = 1,
    Dockerfile = 2,
    Compose = 3,
    Static = 4,
    Nixpacks = 5,
}

/// <summary>
/// A deployable application. Git-based kinds (Git, Dockerfile, Static, Nixpacks, repo-backed Compose) use
/// <see cref="GitSource"/> + <see cref="BuildConfig"/>; DockerImage uses <see cref="ImageSource"/>;
/// Compose uses <see cref="ComposeSource"/>.
/// </summary>
public class Application : Workload
{
    public ApplicationSourceKind SourceKind { get; set; } = ApplicationSourceKind.Git;
    public GitSource? GitSource { get; set; }
    public BuildConfig? BuildConfig { get; set; }
    public ImageSource? ImageSource { get; set; }
    public ComposeSource? ComposeSource { get; set; }

    /// <summary>
    /// Server that builds the image (ADR 0012); null = the server it runs on. When it differs, the image travels through the build server's
    /// <see cref="Server.BuildRegistryId"/>.
    /// </summary>
    public Guid? BuildServerId { get; set; }
    public Server? BuildServer { get; set; }

    public PreviewConfig Previews { get; set; } = new();

    /// <summary>Run with <c>sh -c</c> inside the version that is running now, before a new one replaces it. Skipped when none is running.</summary>
    public string? PreDeployCommand { get; set; }

    /// <summary>Run with <c>sh -c</c> inside the new version once it is healthy; a failure fails the deployment.</summary>
    public string? PostDeployCommand { get; set; }

    /// <summary>The compose service the two commands run in; null when the project has one service.</summary>
    public string? HookService { get; set; }

    /// <summary>One glob per line. A git push deploys only when a changed file matches; empty = every push.</summary>
    public string? WatchPaths { get; set; }
}

/// <summary>Infrastructure from a template (PostgreSQL, Redis, Grafana, ...), runnable like an application.</summary>
public class Service : Workload
{
    public required string TemplateKey { get; set; }
    public string? TemplateVersion { get; set; }
    public required string Image { get; set; }

    /// <summary>Template-specific settings (jsonb), editable after creation.</summary>
    public string ConfigJson { get; set; } = "{}";
}
