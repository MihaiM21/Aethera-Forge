using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aethera.Api.Features.Resources.Services;
using Aethera.Api.Features.Resources.Trust;
using Aethera.Api.Features.Resources.Workloads;
using Aethera.Api.Features.ScheduledTasks;
using Aethera.Domain;

namespace Aethera.Api.Features.Imports;

/// <summary>A volume that comes over by its mount path. It starts empty: the data is moved in its own step.</summary>
internal sealed record ImportedVolume(string Name, string MountPath);

/// <summary>A Coolify database in Aethera's terms: a service of <see cref="TemplateKey"/> with the same image and credentials.</summary>
internal sealed record ImportedDatabase(
    string Name, string Type, string? TemplateKey, string Image, IReadOnlyList<ImportedVariable> Variables, IReadOnlyList<ImportedVolume> Volumes,
    ResourceLimitsRequest? Resources, int? PublicPort, IReadOnlyList<string> Warnings, string? Unsupported);

/// <summary>A Coolify one-click service: a compose application with the file in Aethera.</summary>
internal sealed record ImportedService(
    string Name, string Type, CreateApplicationRequest? Request, CoolifyComposeResult? Compose, IReadOnlyList<ImportedVariable> Variables,
    IReadOnlyList<ImportedDomain> Domains, IReadOnlyList<string> HiddenVariables, IReadOnlyList<string> Volumes, IReadOnlyList<string> Warnings, string? Unsupported);

/// <summary>Databases, one-click services, storages and scheduled tasks of Coolify, next to the applications of <see cref="CoolifyMapper"/>. Pure as well.</summary>
internal static partial class CoolifyResourceMapper
{
    /// <summary>A database engine both sides know: which field of Coolify's answer holds which variable of the image.</summary>
    private sealed record Engine(string TemplateKey, string ConfigField, (string Key, string Field, bool Secret, bool Required)[] Variables);

    private static readonly Dictionary<string, Engine> Engines = new(StringComparer.OrdinalIgnoreCase)
    {
        ["standalone-postgresql"] = new("postgres", "postgres_conf",
            [("POSTGRES_USER", "postgres_user", false, true), ("POSTGRES_PASSWORD", "postgres_password", true, true), ("POSTGRES_DB", "postgres_db", false, false)]),
        ["standalone-mysql"] = new("mysql", "mysql_conf",
            [("MYSQL_ROOT_PASSWORD", "mysql_root_password", true, true), ("MYSQL_USER", "mysql_user", false, false),
             ("MYSQL_PASSWORD", "mysql_password", true, false), ("MYSQL_DATABASE", "mysql_database", false, false)]),
        ["standalone-mariadb"] = new("mariadb", "mariadb_conf",
            [("MARIADB_ROOT_PASSWORD", "mariadb_root_password", true, true), ("MARIADB_USER", "mariadb_user", false, false),
             ("MARIADB_PASSWORD", "mariadb_password", true, false), ("MARIADB_DATABASE", "mariadb_database", false, false)]),
        ["standalone-mongodb"] = new("mongodb", "mongo_conf",
            [("MONGO_INITDB_ROOT_USERNAME", "mongo_initdb_root_username", false, true), ("MONGO_INITDB_ROOT_PASSWORD", "mongo_initdb_root_password", true, true),
             ("MONGO_INITDB_DATABASE", "mongo_initdb_database", false, false)]),
        // Coolify keeps the password of a Redis among its variables; the field is there in older versions.
        ["standalone-redis"] = new("redis", "redis_conf", [("REDIS_PASSWORD", "redis_password", true, true)]),
    };

    /// <summary>Coolify's names for common schedules (its <c>VALID_CRON_STRINGS</c>).</summary>
    private static readonly Dictionary<string, string> Schedules = new(StringComparer.OrdinalIgnoreCase)
    {
        ["every_minute"] = "* * * * *", ["hourly"] = "0 * * * *", ["daily"] = "0 0 * * *", ["weekly"] = "0 0 * * 0", ["monthly"] = "0 0 1 * *", ["yearly"] = "0 0 1 1 *",
    };

    [GeneratedRegex(@"\ASERVICE_(?:FQDN|URL)_(?<name>[A-Z0-9_]+)_(?<port>[0-9]{1,5})\z")]
    private static partial Regex ServicePortVariable();

    // ---- databases ------------------------------------------------------------------------------------------------------------------

    public static ImportedDatabase MapDatabase(JsonObject database, JsonArray? variables, JsonObject? storages)
    {
        var warnings = new List<string>();
        var name = CoolifyMapper.Text(database, "name") ?? CoolifyMapper.Text(database, "uuid") ?? "database";
        var type = CoolifyMapper.Text(database, "database_type") ?? "?";
        var image = CoolifyMapper.Text(database, "image") ?? "";
        var publicPort = CoolifyMapper.Flag(database, "is_public") == true ? CoolifyMapper.Number(CoolifyMapper.Text(database, "public_port")) : null;
        if (!Engines.TryGetValue(type, out var engine))
            return new(name, type, null, image, [], [], null, publicPort, [], "Aethera has no template for this kind of database yet.");
        if (!ApplicationRules.IsImage(image))
            return new(name, type, engine.TemplateKey, image, [], [], null, publicPort, [], "Coolify did not say which image it runs.");

        // A variable set by hand in Coolify wins over the field, as it does there.
        var (extra, _) = CoolifyMapper.Variables(variables ?? [], warnings, generatedNotes: false);
        var values = extra.ToDictionary(v => v.Key, StringComparer.Ordinal);
        var missing = new List<string>();
        foreach (var (key, field, secret, required) in engine.Variables)
        {
            var value = values.TryGetValue(key, out var own) ? own.Value : CoolifyMapper.Text(database, field);
            if (string.IsNullOrEmpty(value))
            {
                if (required) missing.Add(key);
                continue;
            }

            values[key] = new(key, value, secret, IsBuildTime: false, IsRuntime: true);
        }

        var template = ServiceTemplates.Find(engine.TemplateKey)!;
        // The template's own name for the data folder, so it reads like any other service of that template.
        var storage = MapStorages(storages, warnings)
            .Select(v => template.Volumes.FirstOrDefault(t => t.MountPath == v.MountPath) is { } known ? v with { Name = known.Name } : v).ToList();
        // Older Coolify versions do not list storages: the image's usual path is right for all of these engines.
        var volumes = storage.Count > 0 ? storage : template.Volumes.Select(v => new ImportedVolume(v.Name, v.MountPath)).ToList();

        if (CoolifyMapper.Text(database, engine.ConfigField) is not null)
            warnings.Add("It runs with a custom configuration file in Coolify, which is not imported: set what you need before you move the data.");
        if (CoolifyMapper.Flag(database, "enable_ssl") == true)
            warnings.Add("It uses TLS in Coolify and will not here: take sslmode or tls options out of the connection strings that use it.");
        if (CoolifyMapper.Text(database, "custom_docker_run_options") is not null) warnings.Add("Custom docker run options are not imported.");
        if (engine.TemplateKey == "redis" && values.TryGetValue("REDIS_USERNAME", out var user) && user.Value != "default")
            warnings.Add($"The Redis user '{user.Value}' is not created: connect as the default user, or add it.");
        if (publicPort is { } open)
            warnings.Add($"Coolify opens it to the internet on port {open}. It is imported closed. Moving it here with its data opens the same port, unless you choose otherwise.");
        if (CoolifyMapper.Text(database, "ports_mappings") is { } mapped) warnings.Add($"Its published ports ({mapped}) are not imported.");
        if (database["backup_configs"] is JsonArray backups && backups.OfType<JsonObject>().Any(b => CoolifyMapper.Flag(b, "enabled") == true))
            warnings.Add("Coolify backs it up on a schedule: set up a backup policy here too.");

        return new(name, type, engine.TemplateKey, image, values.Values.OrderBy(v => v.Key, StringComparer.Ordinal).ToList(), volumes, CoolifyMapper.Limits(database),
            publicPort, warnings,
            missing.Count == 0 ? null : $"Coolify did not give out {string.Join(", ", missing)}: the token needs the read:sensitive permission.");
    }

    // ---- storages -------------------------------------------------------------------------------------------------------------------

    /// <summary>The named volumes of a resource. Host folders and files Coolify writes become warnings.</summary>
    public static List<ImportedVolume> MapStorages(JsonObject? storages, List<string> warnings)
    {
        var volumes = new List<ImportedVolume>();
        foreach (var item in Items(storages, "persistent_storages"))
        {
            var mount = CoolifyMapper.Text(item, "mount_path");
            if (!VolumeRules.TryNormalizePath(mount, out var path)) { warnings.Add($"The volume at '{mount}' was not understood."); continue; }
            if (CoolifyMapper.Text(item, "host_path") is { } folder)
            {
                warnings.Add($"{path} is the server's folder {folder} in Coolify, which is not imported: copy it into a volume or below /var/lib/aethera.");
                continue;
            }

            if (volumes.All(v => v.MountPath != path)) volumes.Add(new(VolumeRules.NameFromPath(path), path));
        }

        foreach (var item in Items(storages, "file_storages"))
            warnings.Add($"The file or folder mounted at {CoolifyMapper.Text(item, "mount_path") ?? "?"} is not imported.");
        return volumes;
    }

    // ---- services -------------------------------------------------------------------------------------------------------------------

    public static ImportedService MapService(JsonObject service, JsonArray variables, JsonArray? applications, JsonObject? storages, bool keepPorts)
    {
        var warnings = new List<string>();
        var name = CoolifyMapper.Text(service, "name") ?? CoolifyMapper.Text(service, "uuid") ?? "service";
        var type = CoolifyMapper.Text(service, "service_type") ?? "compose";
        ImportedService No(string why) => new(name, type, null, null, [], [], [], [], [], why);

        if (CoolifyMapper.Text(service, "docker_compose_raw") is not { } raw)
            return No("Coolify did not give out its compose file: the token needs the read:sensitive permission.");
        CoolifyComposeResult compose;
        try
        {
            compose = CoolifyComposeFile.Convert(raw, keepPorts: true); // the file keeps them; whether they are published is a setting
        }
        catch (ComposeInvalidException ex)
        {
            return No($"Its compose file could not be read: {ex.Message}");
        }

        warnings.AddRange(compose.Warnings);
        if (!keepPorts && compose.PublishedPorts.Count > 0) warnings.Add(PortsLeftOut(compose.PublishedPorts));
        var (imported, hidden) = CoolifyMapper.Variables(variables, warnings, generatedNotes: false);

        // SERVICE_URL_GRAFANA_3000 is how Coolify notes the port a service answers on.
        var portOf = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Match m in VariableNames(raw).Concat(imported.Select(v => v.Key)).Select(k => ServicePortVariable().Match(k)).Where(m => m.Success))
            if (CoolifyMapper.Number(m.Groups["port"].Value) is > 0 and <= 65535 and var port) portOf[m.Groups["name"].Value] = port;

        var domains = new List<ImportedDomain>();
        foreach (var application in (applications ?? []).OfType<JsonObject>())
        {
            if (CoolifyMapper.Text(application, "name") is not { } part || !compose.Services.Contains(part)) continue;
            foreach (var domain in CoolifyMapper.DomainList(CoolifyMapper.Text(application, "fqdn"), part, warnings))
                domains.Add(domain.TargetPort is null && portOf.TryGetValue(part.ToUpperInvariant().Replace('-', '_'), out var known) ? domain with { TargetPort = known } : domain);
        }

        var volumes = Items(storages, "persistent_storages").Select(v => CoolifyMapper.Text(v, "mount_path")).OfType<string>().Distinct().ToList();
        return new(name, type, new CreateApplicationRequest
        {
            Name = name, SourceKind = "compose", Compose = new ComposeSourceRequest { InlineContent = compose.Content, PublishPorts = keepPorts }, AutoDomain = false,
        }, compose, imported, domains, hidden, volumes, warnings, null);
    }

    public static string PortsLeftOut(IReadOnlyList<string> ports) =>
        $"Published ports left out ({string.Join(", ", ports)}): Coolify holds them on the same server. Publish them again in the settings once it has moved, if something outside connects to them; a move with its data does that by itself.";

    /// <summary>The names in <c>environment:</c> lists that carry no value (<c>- SERVICE_URL_GRAFANA_3000</c>) are not among Coolify's variables.</summary>
    private static IEnumerable<string> VariableNames(string compose) => BareName().Matches(compose).Select(m => m.Value);

    [GeneratedRegex(@"\bSERVICE_(?:FQDN|URL)_[A-Z0-9_]+")]
    private static partial Regex BareName();

    // ---- scheduled tasks ------------------------------------------------------------------------------------------------------------

    /// <param name="composeServices">The services of a compose workload; null for one that is a single container.</param>
    public static List<CreateScheduledTaskRequest> MapTasks(JsonArray? tasks, IReadOnlyList<string>? composeServices, List<string> warnings)
    {
        var result = new List<CreateScheduledTaskRequest>();
        foreach (var task in (tasks ?? []).OfType<JsonObject>())
        {
            var name = CoolifyMapper.Text(task, "name") ?? "task";
            var command = CoolifyMapper.Text(task, "command");
            if (command is null) { warnings.Add($"Coolify did not give out the command of the scheduled task '{name}'."); continue; }

            var frequency = CoolifyMapper.Text(task, "frequency") ?? "";
            var container = CoolifyMapper.Text(task, "container");
            var service = composeServices is null ? null
                : container is not null && composeServices.Contains(container) ? container
                : composeServices.Count == 1 ? composeServices[0] : null;
            if (composeServices is not null && service is null)
            {
                warnings.Add($"The scheduled task '{name}' was left out: it is not clear which service it runs in.");
                continue;
            }

            var unique = name;
            for (var n = 2; result.Any(r => r.Name == unique); n++) unique = $"{name} {n}";
            var request = new CreateScheduledTaskRequest
            {
                Name = unique, Command = command, ComposeService = service, Schedule = Schedules.GetValueOrDefault(frequency.TrimStart('@'), frequency),
                TimeoutSeconds = CoolifyMapper.Within(CoolifyMapper.Text(task, "timeout"), ScheduledTaskRules.MinTimeoutSeconds, ScheduledTaskRules.MaxTimeoutSeconds),
                Enabled = false,
            };
            var validation = new CreateScheduledTaskValidator().Validate(request);
            if (validation.IsValid) result.Add(request);
            else warnings.Add($"The scheduled task '{name}' was left out: {validation.Errors[0].ErrorMessage}");
        }

        if (result.Count > 0)
            warnings.Add($"{result.Count} scheduled task{(result.Count == 1 ? " comes" : "s come")} over switched off, so nothing runs twice. Times are UTC: set the time zone when you switch {(result.Count == 1 ? "it" : "them")} on.");
        return result;
    }

    private static IEnumerable<JsonObject> Items(JsonObject? o, string property) => (o?[property] as JsonArray ?? []).OfType<JsonObject>();
}
