using System.Text.RegularExpressions;
using Aethera.Domain;
using FluentValidation;
using FluentValidation.Results;

namespace Aethera.Api.Features.Resources.Workloads;

// ---- requests -------------------------------------------------------------------------------------------------------------------------

public sealed record GitSourceRequest
{
    public string? Provider { get; init; }
    public string? RepositoryUrl { get; init; }
    public string? Branch { get; init; }
    public string? CommitPin { get; init; }
    public Guid? GitCredentialId { get; init; }
    public bool? AutoDeploy { get; init; }
}

public sealed record ImageSourceRequest
{
    public Guid? RegistryId { get; init; }
    public string? Image { get; init; }
    public string? Tag { get; init; }
    public string? PullPolicy { get; init; }
}

public sealed record ComposeSourceRequest
{
    public string? FilePath { get; init; }
    public string? InlineContent { get; init; }

    /// <summary>Publish the host ports the file asks for. Default true; off lets it run next to something that holds them.</summary>
    public bool? PublishPorts { get; init; }
}

public sealed record BuildConfigRequest
{
    public string? Engine { get; init; }
    public string? Context { get; init; }
    public string? DockerfilePath { get; init; }
    public string? DockerfileInline { get; init; }
    public string? InstallCommand { get; init; }
    public string? BuildCommand { get; init; }
    public string? StartCommand { get; init; }
    public string? OutputDirectory { get; init; }

    /// <summary>Plain build arguments. Secrets belong in build-time environment variables, not here.</summary>
    public Dictionary<string, string>? BuildArgs { get; init; }

    public bool? CacheEnabled { get; init; }
    public string? TargetPlatform { get; init; }
}

public sealed record DeploySettingsRequest
{
    /// <summary>Run inside the version that is running now, before a new one replaces it.</summary>
    public string? PreDeployCommand { get; init; }

    /// <summary>Run inside the new version once it is healthy; a failure fails the deployment.</summary>
    public string? PostDeployCommand { get; init; }

    /// <summary>The compose service the commands run in (compose applications with several services).</summary>
    public string? Service { get; init; }

    /// <summary>A git push deploys only when a changed file matches one of these globs; empty = every push. Replaces the whole list.</summary>
    public List<string>? WatchPaths { get; init; }
}

public sealed record DeploySettingsResponse(string? PreDeployCommand, string? PostDeployCommand, string? Service, IReadOnlyList<string> WatchPaths);

public sealed record CreateApplicationRequest
{
    public string? Name { get; init; }
    public string? Slug { get; init; }
    public string? Description { get; init; }
    public Guid? EnvironmentId { get; init; }

    /// <summary>
    /// The server it runs on. Absent = Aethera chooses (ADR 0012): the best eligible server for an application by role and unreserved memory, or a
    /// 422 <c>placement.no_eligible_server</c> when none accepts it. A server against its roles is accepted, with a warning in the response.
    /// </summary>
    public Guid? ServerId { get; init; }

    /// <summary>
    /// The server that builds the image (an active server of the organization); absent = the server it runs on. When it differs, the image travels
    /// through the build server's registry. Only for source kinds that build.
    /// </summary>
    public Guid? BuildServerId { get; init; }

    /// <summary><c>git</c>, <c>dockerImage</c>, <c>dockerfile</c>, <c>compose</c>, <c>static</c> or <c>nixpacks</c>.</summary>
    public string? SourceKind { get; init; }

    public GitSourceRequest? GitSource { get; init; }
    public ImageSourceRequest? Image { get; init; }
    public ComposeSourceRequest? Compose { get; init; }
    public BuildConfigRequest? Build { get; init; }
    public RuntimeRequest? Runtime { get; init; }
    public DeploySettingsRequest? Deploy { get; init; }

    /// <summary>
    /// Give the application an automatic domain (<c>&lt;slug&gt;-&lt;id&gt;.&lt;server wildcard domain or ip.sslip.io&gt;</c>, ADR 0011). Default true; send
    /// false when a domain of your own follows. Compose applications get theirs at the first deployment, once their services are known.
    /// </summary>
    public bool? AutoDomain { get; init; }
}

/// <summary>JSON merge patch of an application: nested objects are merged property by property, arrays (ports) are replaced.</summary>
public sealed record UpdateApplicationRequest
{
    [NotClearable] public string? Name { get; init; }
    public string? Description { get; init; }
    [NotClearable] public Guid? ServerId { get; init; }

    /// <summary>See <see cref="CreateApplicationRequest.BuildServerId"/>; null = build on the server it runs on.</summary>
    public Guid? BuildServerId { get; init; }

    [NotClearable] public GitSourceRequest? GitSource { get; init; }
    [NotClearable] public ImageSourceRequest? Image { get; init; }
    [NotClearable] public ComposeSourceRequest? Compose { get; init; }
    public BuildConfigRequest? Build { get; init; }
    [NotClearable] public RuntimeRequest? Runtime { get; init; }
    [NotClearable] public DeploySettingsRequest? Deploy { get; init; }

    /// <summary>
    /// Extra container labels (e.g. Traefik middlewares), merged over the generated ones. Replaces the whole map; null or <c>{}</c> clears it.
    /// Administrators only. Names starting <c>aethera.</c> or <c>traefik.docker.network</c> are refused.
    /// </summary>
    public Dictionary<string, string>? CustomLabels { get; init; }
}

// ---- responses ------------------------------------------------------------------------------------------------------------------------

public sealed record GitSourceResponse(
    GitProvider Provider, string RepositoryUrl, string Branch, string? CommitPin, Guid? GitCredentialId, bool AutoDeploy);

public sealed record ImageSourceResponse(Guid? RegistryId, string Image, string Tag, ImagePullPolicy PullPolicy);

public sealed record ComposeSourceResponse(string? FilePath, string? InlineContent, bool PublishPorts = true);

public sealed record BuildConfigResponse(
    string Engine, string Context, string? DockerfilePath, string? DockerfileInline, string? InstallCommand, string? BuildCommand,
    string? StartCommand, string? OutputDirectory, System.Text.Json.Nodes.JsonObject BuildArgs, bool CacheEnabled, string? TargetPlatform);

/// <summary>The shape of the workload fields common to applications and services.</summary>
public sealed record WorkloadStatusResponse(
    DesiredState DesiredState, WorkloadStatus Status, string? StatusReason, DateTimeOffset? StatusChangedAt, DateTimeOffset? StatusObservedAt,
    Guid? CurrentDeploymentId);

public sealed record ApplicationResponse(
    Guid Id, string Name, string Slug, string? Description, Guid ProjectId, Guid EnvironmentId, Guid ServerId, ApplicationSourceKind SourceKind,
    WorkloadStatusResponse State, GitSourceResponse? GitSource, ImageSourceResponse? Image, ComposeSourceResponse? Compose,
    BuildConfigResponse? Build, RuntimeResponse Runtime, System.Text.Json.Nodes.JsonObject CustomLabels, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    DeploySettingsResponse Deploy, Guid? BuildServerId = null, IReadOnlyList<string>? Warnings = null, string? ImportedFrom = null);

/// <summary>Lighter list shape (no build/runtime blobs).</summary>
public sealed record ApplicationSummary(
    Guid Id, string Name, string Slug, string? Description, Guid ProjectId, Guid EnvironmentId, Guid ServerId, ApplicationSourceKind SourceKind,
    DesiredState DesiredState, WorkloadStatus Status, string? StatusReason, Guid? CurrentDeploymentId, string? RepositoryUrl, string? Image,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

// ---- validation -----------------------------------------------------------------------------------------------------------------------

public static partial class ApplicationRules
{
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._\-/:@]*\z")]
    private static partial Regex ImagePattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9_.\-]{0,127}\z")]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"\A[0-9a-fA-F]{7,64}\z")]
    private static partial Regex CommitPattern();

    [GeneratedRegex(@"\A[a-z0-9]+/[a-z0-9]+(/[a-z0-9]+)?\z")]
    private static partial Regex PlatformPattern();

    public const string RelativePathMessage =
        "Must be a path inside the repository: relative, with '/' separators, no '..' segment, no leading '/', '~' or '-', no backslash.";

    public static readonly string[] BuildEngineNames = [BuildEngines.Dockerfile, BuildEngines.Nixpacks, BuildEngines.Static];

    public static readonly ApplicationSourceKind[] GitBackedKinds =
        [ApplicationSourceKind.Git, ApplicationSourceKind.Dockerfile, ApplicationSourceKind.Static, ApplicationSourceKind.Nixpacks];

    public static bool UsesBuild(ApplicationSourceKind kind) => GitBackedKinds.Contains(kind);

    public static bool UsesGit(ApplicationSourceKind kind) => GitBackedKinds.Contains(kind) || kind == ApplicationSourceKind.Compose;

    /// <summary>The build engine a kind implies; <c>git</c> may pick any engine.</summary>
    public static string? EngineOf(ApplicationSourceKind kind) => kind switch
    {
        ApplicationSourceKind.Dockerfile => BuildEngines.Dockerfile,
        ApplicationSourceKind.Nixpacks => BuildEngines.Nixpacks,
        ApplicationSourceKind.Static => BuildEngines.Static,
        _ => null,
    };

    public static bool IsRepositoryUrl(string value) => BuildInputRules.IsSafeRepositoryUrl(value);
    public static bool IsImage(string value) => ImagePattern().IsMatch(value);
    public static bool IsTag(string value) => TagPattern().IsMatch(value);
    public static bool IsCommit(string value) => CommitPattern().IsMatch(value);
    public static bool IsPlatform(string value) => PlatformPattern().IsMatch(value);
}

public abstract class GitSourceValidator : AbstractValidator<GitSourceRequest>
{
    // Not constructible by the container (assembly scanning registers validators): use the two concrete classes.
    protected GitSourceValidator(bool create)
    {
        var url = RuleFor(x => x.RepositoryUrl);
        if (create) url.NotEmpty();
        url.MaximumLength(1000).Must(u => u is null || ApplicationRules.IsRepositoryUrl(u)).WithErrorCode("pattern")
            .WithMessage("Must be an http(s), ssh or git URL, or an scp-style address such as git@host:org/repo.git (no file://, ext:: or '-' at the start of a user or host).");
        RuleFor(x => x.Provider).MustBeEnum<GitSourceRequest, GitProvider>();
        RuleFor(x => x.Branch).MaximumLength(255).Must(b => b is null || BuildInputRules.IsSafeGitRef(b)).WithErrorCode("pattern")
            .WithMessage("Must be a valid git ref: it cannot start with '-', contain whitespace, control characters or any of ~ ^ : ? * [ \\, '..' or '@{'.");
        RuleFor(x => x.CommitPin).Must(c => c is null || ApplicationRules.IsCommit(c)).WithErrorCode("pattern")
            .WithMessage("Must be a hexadecimal commit id (7-64 characters).");
    }
}

public abstract class ImageSourceValidator : AbstractValidator<ImageSourceRequest>
{
    protected ImageSourceValidator(bool create)
    {
        var image = RuleFor(x => x.Image);
        if (create) image.NotEmpty();
        image.MaximumLength(500).Must(v => v is null || ApplicationRules.IsImage(v)).WithErrorCode("pattern")
            .WithMessage("Must be an image reference such as nginx, ghcr.io/org/app or org/app@sha256:...");
        RuleFor(x => x.Tag).Must(t => t is null || ApplicationRules.IsTag(t)).WithErrorCode("pattern").WithMessage("Must be a valid image tag.");
        RuleFor(x => x.PullPolicy).MustBeEnum<ImageSourceRequest, ImagePullPolicy>();
    }
}

public sealed class GitSourceCreateValidator() : GitSourceValidator(create: true);

public sealed class GitSourceUpdateValidator() : GitSourceValidator(create: false);

public sealed class ImageSourceCreateValidator() : ImageSourceValidator(create: true);

public sealed class ImageSourceUpdateValidator() : ImageSourceValidator(create: false);

public sealed class ComposeSourceValidator : AbstractValidator<ComposeSourceRequest>
{
    private const string RelativePathMessage = ApplicationRules.RelativePathMessage;

    public ComposeSourceValidator()
    {
        RuleFor(x => x.FilePath).MaximumLength(500).Must(BuildInputRules.IsSafeRelativePath).WithErrorCode("pattern").WithMessage(RelativePathMessage);
        RuleFor(x => x.InlineContent).MaximumLength(Trust.ComposeInspector.MaxChars);
    }
}

public sealed class BuildConfigValidator : AbstractValidator<BuildConfigRequest>
{
    private const string RelativePathMessage = ApplicationRules.RelativePathMessage;

    public BuildConfigValidator()
    {
        RuleFor(x => x.Engine).Must(e => e is null || ApplicationRules.BuildEngineNames.Contains(e)).WithErrorCode("invalid_enum")
            .WithMessage($"Must be one of: {string.Join(", ", ApplicationRules.BuildEngineNames)}.");
        RuleFor(x => x.Context).MaximumLength(500).Must(BuildInputRules.IsSafeRelativePath).WithErrorCode("pattern").WithMessage(RelativePathMessage);
        RuleFor(x => x.DockerfilePath).MaximumLength(500).Must(BuildInputRules.IsSafeRelativePath).WithErrorCode("pattern").WithMessage(RelativePathMessage);
        RuleFor(x => x.DockerfileInline).MaximumLength(64 * 1024);
        RuleFor(x => x.InstallCommand).MaximumLength(2000);
        RuleFor(x => x.BuildCommand).MaximumLength(2000);
        RuleFor(x => x.StartCommand).MaximumLength(2000);
        RuleFor(x => x.OutputDirectory).MaximumLength(500).Must(BuildInputRules.IsSafeRelativePath).WithErrorCode("pattern").WithMessage(RelativePathMessage);
        RuleFor(x => x.TargetPlatform).Must(p => p is null || ApplicationRules.IsPlatform(p)).WithErrorCode("pattern")
            .WithMessage("Must look like linux/amd64 or linux/arm64.");
        RuleFor(x => x.BuildArgs).Must(a => a is null || a.Count <= 100).WithErrorCode("too_long").WithMessage("At most 100 build arguments.")
            .Must(a => a is null || a.Keys.All(EnvironmentVariable.IsValidKey)).WithErrorCode("pattern")
            .WithMessage("Argument names must look like environment variable names.");
    }
}

public sealed partial class DeploySettingsValidator : AbstractValidator<DeploySettingsRequest>
{
    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_.\-]{0,127}\z")]
    private static partial Regex ServicePattern();

    public DeploySettingsValidator()
    {
        RuleFor(x => x.PreDeployCommand).MaximumLength(4000).Must(c => c?.Contains('\0') != true).WithErrorCode("pattern").WithMessage("Must not contain NUL.");
        RuleFor(x => x.PostDeployCommand).MaximumLength(4000).Must(c => c?.Contains('\0') != true).WithErrorCode("pattern").WithMessage("Must not contain NUL.");
        RuleFor(x => x.Service).Must(s => s is null or "" || ServicePattern().IsMatch(s)).WithErrorCode("pattern")
            .WithMessage("Must be a compose service name.");
        RuleFor(x => x.WatchPaths).Must(p => p is null || p.Count <= 50).WithErrorCode("too_long").WithMessage("At most 50 watch paths.")
            .Must(p => p is null || p.All(x => x is { Length: <= 200 } && !x.Any(char.IsControl))).WithErrorCode("pattern")
            .WithMessage("Each path is one glob of at most 200 characters.");
    }
}

public sealed class CreateApplicationValidator : AbstractValidator<CreateApplicationRequest>
{
    public CreateApplicationValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Slug).Must(Slug.IsValid).WithErrorCode("pattern")
            .WithMessage("Use lowercase letters, digits and single hyphens (1-63 characters).").When(x => x.Slug is not null);
        RuleFor(x => x.Description).MaximumLength(2000);
        RuleFor(x => x.EnvironmentId).NotNull();
        RuleFor(x => x.SourceKind).NotEmpty().MustBeEnum<CreateApplicationRequest, ApplicationSourceKind>();

        RuleFor(x => x.GitSource).SetValidator(new GitSourceCreateValidator()!);
        RuleFor(x => x.Image).SetValidator(new ImageSourceCreateValidator()!);
        RuleFor(x => x.Compose).SetValidator(new ComposeSourceValidator()!);
        RuleFor(x => x.Build).SetValidator(new BuildConfigValidator()!);
        RuleFor(x => x.Runtime).SetValidator(new RuntimeRequestValidator()!);
        RuleFor(x => x.Deploy).SetValidator(new DeploySettingsValidator()!);

        // Per source kind: which configuration is required, and which does not apply.
        When(x => EnumText.Parse<ApplicationSourceKind>(x.SourceKind) is not null, () =>
        {
            RuleFor(x => x).Custom((x, context) =>
            {
                var kind = EnumText.Parse<ApplicationSourceKind>(x.SourceKind)!.Value;
                void Fail(string property, string message, string code) =>
                    context.AddFailure(new ValidationFailure(property, message) { ErrorCode = code });
                void Missing(string property, string message) => Fail(property, message, "required");
                void NotApplicable(string property) => Fail(property, $"Does not apply to source kind '{x.SourceKind}'.", "not_applicable");

                if (ApplicationRules.UsesBuild(kind) && x.GitSource is null) Missing("GitSource", "A git source is required for this source kind.");
                if (kind == ApplicationSourceKind.DockerImage && x.Image is null) Missing("Image", "An image is required for source kind 'dockerImage'.");
                if (kind == ApplicationSourceKind.Compose)
                {
                    if (x.Compose is null) Missing("Compose", "A compose source is required for source kind 'compose'.");
                    else if (!string.IsNullOrWhiteSpace(x.Compose.FilePath) && x.GitSource is null)
                        Missing("GitSource", "A compose file path needs the git source it lives in.");
                    if (x.Compose is not null && !(!string.IsNullOrWhiteSpace(x.Compose.FilePath) ^ !string.IsNullOrWhiteSpace(x.Compose.InlineContent)))
                        Missing("Compose.FilePath", "Provide exactly one of filePath (a file in the repository) or inlineContent.");
                }

                if (!ApplicationRules.UsesGit(kind) && x.GitSource is not null) NotApplicable("GitSource");
                if (kind != ApplicationSourceKind.DockerImage && x.Image is not null) NotApplicable("Image");
                if (kind != ApplicationSourceKind.Compose && x.Compose is not null) NotApplicable("Compose");
                if (!ApplicationRules.UsesBuild(kind) && x.Build is not null) NotApplicable("Build");
                if (!ApplicationRules.UsesBuild(kind) && x.BuildServerId is not null) NotApplicable("BuildServerId");
                if (!ApplicationRules.UsesGit(kind) && x.Deploy?.WatchPaths is { Count: > 0 }) NotApplicable("Deploy.WatchPaths");
                if (kind != ApplicationSourceKind.Compose && !string.IsNullOrEmpty(x.Deploy?.Service)) NotApplicable("Deploy.Service");

                if (x.Build?.Engine is { } engine && ApplicationRules.EngineOf(kind) is { } implied && engine != implied)
                    Fail("Build.Engine", $"Source kind '{x.SourceKind}' builds with '{implied}'.", ResourceProblemCodes.Mismatch);
            });
        });
    }
}

public sealed class UpdateApplicationValidator : AbstractValidator<UpdateApplicationRequest>
{
    public UpdateApplicationValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200).When(x => x.Name is not null);
        RuleFor(x => x.Description).MaximumLength(2000);
        RuleFor(x => x.GitSource).SetValidator(new GitSourceUpdateValidator()!);
        RuleFor(x => x.Image).SetValidator(new ImageSourceUpdateValidator()!);
        RuleFor(x => x.Compose).SetValidator(new ComposeSourceValidator()!);
        RuleFor(x => x.Build).SetValidator(new BuildConfigValidator()!);
        RuleFor(x => x.Runtime).SetValidator(new RuntimeRequestValidator()!);
        RuleFor(x => x.Deploy).SetValidator(new DeploySettingsValidator()!);
        RuleFor(x => x.CustomLabels).Custom((labels, context) =>
        {
            if (labels is null) return;
            foreach (var (key, message) in Aethera.Engine.Proxy.CustomLabelRules.Validate(labels))
                context.AddFailure(new ValidationFailure("CustomLabels", key.Length > 0 ? $"{key}: {message}" : message) { ErrorCode = "invalid" });
        });
    }
}
