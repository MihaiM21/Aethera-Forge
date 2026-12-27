using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aethera.Api.Features.Resources.Workloads;
using Aethera.Domain;

namespace Aethera.Api.Features.Imports;

/// <summary>A variable as it will be created.</summary>
internal sealed record ImportedVariable(string Key, string Value, bool IsSecret, bool IsBuildTime, bool IsRuntime);

/// <summary>A domain Coolify serves the application on.</summary>
/// <param name="TargetPort">The container port, when the address in Coolify names one (<c>https://app.example.com:3000</c>).</param>
internal sealed record ImportedDomain(string Hostname, string PathPrefix, bool Https, string? ComposeService, int? TargetPort = null);

/// <summary>A Coolify application in Aethera's terms. <see cref="Unsupported"/> says why it cannot be created.</summary>
internal sealed record ImportedApplication(
    CreateApplicationRequest Request, IReadOnlyList<ImportedVariable> Variables, IReadOnlyList<ImportedDomain> Domains,
    IReadOnlyList<string> HiddenVariables, IReadOnlyList<string> Warnings, string? Unsupported)
{
    /// <summary>The host ports it publishes in Coolify.</summary>
    public IReadOnlyList<string> PublishedPorts { get; init; } = [];

    /// <summary>The services of its compose file, when Coolify gave the file out; null for a single container.</summary>
    public IReadOnlyList<string>? ComposeServices { get; init; }
}

/// <summary>
/// Translates what Coolify's API says about an application into what Aethera creates. Pure, and tolerant: a setting that has no
/// counterpart becomes a warning, never a silent loss. The result goes through the same validation as any create request.
/// </summary>
internal static partial class CoolifyMapper
{
    [GeneratedRegex("(?i)(password|passwd|pwd|secret|token|api_?key|private|credential|dsn|salt|_key(_|$)|^key$)")]
    private static partial Regex SecretName();

    [GeneratedRegex(@"^[a-z][a-z0-9+.\-]*://[^/\s:@]*:[^/\s@]+@", RegexOptions.IgnoreCase)]
    private static partial Regex UrlWithPassword();

    public static bool LooksSecret(string key, string value) => SecretName().IsMatch(key) || UrlWithPassword().IsMatch(value);

    /// <param name="keepPorts">Publish the same host ports. Off, because on the same server Coolify still holds them.</param>
    public static ImportedApplication Map(JsonObject application, JsonArray variables, bool keepPorts = false)
    {
        var warnings = new List<string>();
        var name = Text(application, "name") ?? Text(application, "uuid") ?? "application";
        var pack = (Text(application, "build_pack") ?? "nixpacks").ToLowerInvariant();
        var settings = application["settings"] as JsonObject;
        var baseDirectory = Relative(Text(application, "base_directory"));
        string? unsupported = null;

        ApplicationSourceKind kind;
        GitSourceRequest? git = null;
        ImageSourceRequest? image = null;
        ComposeSourceRequest? compose = null;
        BuildConfigRequest? build = null;

        if (pack == "dockerimage" || (Text(application, "git_repository") is null && Text(application, "docker_registry_image_name") is not null))
        {
            kind = ApplicationSourceKind.DockerImage;
            image = new ImageSourceRequest { Image = Text(application, "docker_registry_image_name"), Tag = Text(application, "docker_registry_image_tag") };
        }
        else
        {
            var repository = Text(application, "git_repository");
            if (repository is not null && !repository.Contains("://", StringComparison.Ordinal) && !repository.StartsWith("git@", StringComparison.Ordinal))
            {
                repository = "https://github.com/" + repository.TrimStart('/');
                warnings.Add($"Coolify only stores 'owner/name' for this repository: github.com is assumed ({repository}).");
            }

            var commit = Text(application, "git_commit_sha");
            git = new GitSourceRequest
            {
                RepositoryUrl = repository, Branch = Text(application, "git_branch") ?? "main", AutoDeploy = false,
                CommitPin = commit is null || commit.Equals("HEAD", StringComparison.OrdinalIgnoreCase) ? null : commit,
            };
            if (application["private_key_id"] is not null)
                warnings.Add("Coolify clones this with a deploy key: add one under Settings > Git credentials and select it on the application.");

            var dockerfile = Text(application, "dockerfile");
            if (dockerfile is not null && repository is not null && repository.Contains("coollabsio/coolify", StringComparison.OrdinalIgnoreCase))
                unsupported = "Its Dockerfile is pasted into Coolify, with no repository behind it. Put it in a repository first.";

            var isStatic = pack == "static" || Flag(settings, "is_static") == true;
            if (pack == "dockercompose")
            {
                kind = ApplicationSourceKind.Compose;
                var file = Relative(Text(application, "docker_compose_location")) ?? "docker-compose.yaml";
                compose = new ComposeSourceRequest { FilePath = baseDirectory is null ? file : $"{baseDirectory}/{file}" };
            }
            else
            {
                kind = isStatic ? ApplicationSourceKind.Static
                    : pack == "dockerfile" ? ApplicationSourceKind.Dockerfile : ApplicationSourceKind.Nixpacks;
                if (pack == "railpack") warnings.Add("Coolify builds this with Railpack, which Aethera does not have: Nixpacks is used instead.");
                if (isStatic && pack != "static") warnings.Add("A static site in Coolify: check the build command and the output directory.");
                build = new BuildConfigRequest
                {
                    Context = baseDirectory ?? ".",
                    DockerfilePath = pack == "dockerfile" ? Relative(Text(application, "dockerfile_location")) : null,
                    InstallCommand = pack == "dockerfile" ? null : Text(application, "install_command"),
                    BuildCommand = pack == "dockerfile" ? null : Text(application, "build_command"),
                    StartCommand = pack == "dockerfile" || isStatic ? null : Text(application, "start_command"),
                    OutputDirectory = isStatic ? Relative(Text(application, "publish_directory")) : null,
                };
                if (Text(application, "dockerfile_target_build") is { } target)
                    warnings.Add($"The Docker build stage '{target}' is not supported: the last stage of the Dockerfile is built.");
            }
        }

        if (Text(application, "custom_docker_run_options") is not null) warnings.Add("Custom docker run options are not imported.");
        if (Flag(application, "is_http_basic_auth_enabled") == true) warnings.Add("HTTP basic auth is not imported: set it on the domain.");

        var preDeploy = Text(application, "pre_deployment_command");
        var postDeploy = Text(application, "post_deployment_command");
        var watch = (Text(application, "watch_paths") ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        DeploySettingsRequest? deploy = preDeploy is null && postDeploy is null && (watch.Count == 0 || git is null)
            ? null
            : new DeploySettingsRequest
            {
                PreDeployCommand = preDeploy, PostDeployCommand = postDeploy, WatchPaths = git is null ? null : watch,
                Service = kind != ApplicationSourceKind.Compose ? null
                    : Text(application, "post_deployment_command_container") ?? Text(application, "pre_deployment_command_container"),
            };

        var (imported, hidden) = Variables(variables, warnings);
        var domains = Domains(application, kind, warnings);
        var published = Text(application, "ports_mappings") is { } mapped && kind != ApplicationSourceKind.Compose
            ? mapped.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList() : [];
        if (published.Count > 0 && !keepPorts) warnings.Add(CoolifyResourceMapper.PortsLeftOut(published));
        IReadOnlyList<string>? services = kind == ApplicationSourceKind.Compose ? [] : null;
        if (kind == ApplicationSourceKind.Compose && Text(application, "docker_compose_raw") is { } raw)
        {
            try
            {
                var file = CoolifyComposeFile.Convert(raw, keepPorts: true);
                (services, published) = (file.Services, file.PublishedPorts.ToList());
                if (published.Count > 0)
                    warnings.Add($"Its compose file publishes {string.Join(", ", published)}. On the same server Coolify holds these ports, so it cannot be deployed while its Coolify copy runs.");
            }
            catch (Aethera.Api.Features.Resources.Trust.ComposeInvalidException)
            {
                // Read from the repository when it is deployed; what Coolify remembers of it only serves the hints above.
            }
        }

        var request = new CreateApplicationRequest
        {
            Name = name, SourceKind = JsonNamingPolicy.CamelCase.ConvertName(kind.ToString()), GitSource = git, Image = image, Compose = compose,
            Build = build, Deploy = deploy, Runtime = Runtime(application, kind, keepPorts, warnings),
        };
        return new(request, imported, domains, hidden, warnings, unsupported) { PublishedPorts = published, ComposeServices = services };
    }

    /// <param name="generatedNotes">Point out the values Coolify generates (<c>SERVICE_*</c>); a service's own file is full of them.</param>
    internal static (IReadOnlyList<ImportedVariable>, IReadOnlyList<string>) Variables(JsonArray source, List<string> warnings, bool generatedNotes = true)
    {
        var result = new Dictionary<string, ImportedVariable>(StringComparer.Ordinal);
        var hidden = new List<string>();
        foreach (var item in source.OfType<JsonObject>())
        {
            if (Flag(item, "is_preview") == true) continue; // Coolify's preview copies; Aethera has its own preview settings
            var key = Text(item, "key");
            if (key is null) continue;
            var value = Raw(item, "value");
            if (value is not null && value.Contains("{{", StringComparison.Ordinal) && Raw(item, "real_value") is { Length: > 0 } real)
                value = Unquote(real);

            if (value is null) { hidden.Add(key); continue; }
            if (!EnvironmentVariable.IsValidKey(key) || key.Length > 255) { warnings.Add($"'{key}' is not a valid variable name and was left out."); continue; }
            if (value.Length > EnvVarRules.MaxValueLength) { warnings.Add($"'{key}' is too long and was left out."); continue; }
            if (value.Contains("{{", StringComparison.Ordinal))
                warnings.Add($"'{key}' refers to a Coolify shared variable: create it as a project or environment variable, or replace it.");
            if (generatedNotes && key.StartsWith("SERVICE_", StringComparison.Ordinal))
                warnings.Add($"'{key}' is one of the values Coolify generates; check that it is still right.");

            var build = Flag(item, "is_buildtime") ?? Flag(item, "is_build_time") ?? false;
            var runtime = Flag(item, "is_runtime") ?? true;
            result[key] = new(key, value, Flag(item, "is_shown_once") == true || LooksSecret(key, value), build, runtime || !build);
        }

        return (result.Values.OrderBy(v => v.Key, StringComparer.Ordinal).ToList(), hidden.Distinct().Order(StringComparer.Ordinal).ToList());
    }

    private static RuntimeRequest? Runtime(JsonObject application, ApplicationSourceKind kind, bool keepPorts, List<string> warnings)
    {
        var ports = new List<PortRequest>();
        var exposed = (Text(application, "ports_exposes") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(p => Number(p)).FirstOrDefault(p => p is > 0 and <= 65535);
        var mappings = new List<(int Host, int Container)>();
        foreach (var mapping in (Text(application, "ports_mappings") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = mapping.Split(':');
            if (parts.Length >= 2 && Number(parts[^2]) is { } host && Number(parts[^1].Split('/')[0]) is { } container) mappings.Add((host, container));
            else warnings.Add($"The port mapping '{mapping}' was not understood.");
        }

        // A compose file publishes its own ports.
        if (kind != ApplicationSourceKind.Compose)
        {
            if (exposed is { } port)
            {
                var published = mappings.FirstOrDefault(m => m.Container == port);
                ports.Add(new PortRequest { ContainerPort = port, IsHttp = true, PublishedPort = keepPorts && published.Container == port ? published.Host : null });
                mappings.Remove(published);
            }

            ports.AddRange(mappings.Select(m => new PortRequest { ContainerPort = m.Container, PublishedPort = keepPorts ? m.Host : null, IsHttp = false }));
        }

        HealthCheckRequest? health = null;
        if (Flag(application, "health_check_enabled") == true && kind != ApplicationSourceKind.Compose)
        {
            if (string.Equals(Text(application, "health_check_type"), "cmd", StringComparison.OrdinalIgnoreCase))
                warnings.Add("The command health check is not imported: use an HTTP or TCP check, or the image's HEALTHCHECK.");
            else
                health = new HealthCheckRequest
                {
                    Type = "http",
                    Path = Text(application, "health_check_path") is { } path ? "/" + path.TrimStart('/') : "/",
                    Port = Number(Text(application, "health_check_port")),
                    IntervalSeconds = Within(Text(application, "health_check_interval"), 1, 3600),
                    TimeoutSeconds = Within(Text(application, "health_check_timeout"), 1, 600),
                    Retries = Within(Text(application, "health_check_retries"), 1, 100),
                    StartPeriodSeconds = Within(Text(application, "health_check_start_period"), 0, 3600),
                };
        }

        var resources = Limits(application);
        return ports.Count == 0 && health is null && resources is null ? null : new RuntimeRequest
        {
            Ports = ports.Count == 0 ? null : ports, HealthCheck = health, Resources = resources,
        };
    }

    internal static ResourceLimitsRequest? Limits(JsonObject resource)
    {
        var memory = Bytes(Text(resource, "limits_memory"));
        var cpus = double.TryParse(Text(resource, "limits_cpus"), NumberStyles.Float, CultureInfo.InvariantCulture, out var c) && c is > 0 and <= 1024 ? c : (double?)null;
        return memory is null && cpus is null ? null : new ResourceLimitsRequest { MemoryLimitBytes = memory, CpuLimitCores = cpus };
    }

    /// <summary>Coolify's comma-separated addresses. A port in one is the container's: the site itself is always on 80 and 443.</summary>
    internal static IEnumerable<ImportedDomain> DomainList(string? list, string? service, List<string> warnings)
    {
        foreach (var entry in (list ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Uri.TryCreate(entry, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                warnings.Add($"The domain '{entry}' was not understood.");
                continue;
            }

            yield return new(uri.Host, uri.AbsolutePath, uri.Scheme == Uri.UriSchemeHttps, service, uri.IsDefaultPort ? null : uri.Port);
        }
    }

    private static IReadOnlyList<ImportedDomain> Domains(JsonObject application, ApplicationSourceKind kind, List<string> warnings)
    {
        var result = new List<ImportedDomain>();

        void Add(string? list, string? service) => result.AddRange(DomainList(list, service, warnings));

        if (kind != ApplicationSourceKind.Compose)
        {
            Add(Text(application, "fqdn"), null);
            return result;
        }

        // {"web":{"domain":"https://example.com"}}, as a string.
        if (Text(application, "docker_compose_domains") is { } json)
        {
            try
            {
                if (JsonNode.Parse(json) is JsonObject services)
                    foreach (var (service, value) in services)
                        Add(value is JsonObject o ? Text(o, "domain") : null, service);
            }
            catch (JsonException)
            {
                warnings.Add("The domains of the compose services were not understood.");
            }
        }

        return result;
    }

    // ---- reading Coolify's loosely typed JSON ------------------------------------------------------------------------------------------

    /// <summary>A string (or number) property, null when absent or empty.</summary>
    public static string? Text(JsonObject? o, string property) => Raw(o, property) is { } s && s.Trim().Length > 0 ? s.Trim() : null;

    private static string? Raw(JsonObject? o, string property) =>
        o?[property] is JsonValue v
            ? v.GetValueKind() switch { JsonValueKind.String => v.GetValue<string>(), JsonValueKind.Number => v.ToJsonString(), _ => null }
            : null;

    internal static bool? Flag(JsonObject? o, string property) =>
        o?[property] is JsonValue v
            ? v.GetValueKind() switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number => v.ToJsonString() != "0",
                _ => null,
            }
            : null;

    internal static int? Number(string? value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    internal static int? Within(string? value, int min, int max) => Number(value) is { } n ? Math.Clamp(n, min, max) : null;

    private static string? Relative(string? path) => path?.Trim().Trim('/') is { Length: > 0 } p ? p : null;

    private static string Unquote(string value) =>
        value.Length >= 2 && value[0] == '\'' && value[^1] == '\'' ? value[1..^1] : value;

    /// <summary>Docker's memory syntax (<c>512m</c>, <c>1g</c>); "0" and nonsense mean no limit.</summary>
    private static long? Bytes(string? value)
    {
        if (value is null) return null;
        var text = value.Trim().ToLowerInvariant().TrimEnd('b');
        var factor = text.EndsWith('g') ? 1L << 30 : text.EndsWith('m') ? 1L << 20 : text.EndsWith('k') ? 1L << 10 : 1L;
        if (factor > 1) text = text[..^1];
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n <= 0 || n * factor > long.MaxValue / 2) return null;
        var bytes = (long)(n * factor);
        return bytes >= ResourceLimitsValidator.MinMemoryBytes ? bytes : null;
    }
}
