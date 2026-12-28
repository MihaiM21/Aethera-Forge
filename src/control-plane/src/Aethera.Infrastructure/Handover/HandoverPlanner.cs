using System.Globalization;
using System.Text.RegularExpressions;
using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Engine.Deployments;

namespace Aethera.Infrastructure.Handover;

/// <summary>Where the visitors of an application go (ADR 0019).</summary>
public enum HandoverState
{
    /// <summary>To its copy in Coolify.</summary>
    Coolify = 0,

    /// <summary>To Aethera, through the bridge behind Coolify's proxy. The Coolify copy is stopped and kept.</summary>
    Aethera = 1,

    /// <summary>A switch or a way back stopped half way: both can be run again.</summary>
    Unfinished = 2,
}

/// <summary>A container of the application in Coolify.</summary>
/// <param name="Service">Its compose service; null for an application of one container.</param>
/// <param name="Routed">Coolify's proxy sends visitors to it.</param>
/// <param name="DataPaths">Writable volumes and folders it keeps data in.</param>
public sealed record FormerContainer(string Name, string? Service, string Image, bool Running, bool Routed, IReadOnlyList<string> DataPaths);

/// <summary>A volume of the copy in Coolify and the one here that gets its data (ADR 0020).</summary>
/// <param name="Path">Where the application sees it, in both.</param>
public sealed record DataVolume(string Container, string? Service, string Path, string Source, string Target);

/// <summary>A port of the server on which Coolify lets connections in to this workload.</summary>
/// <param name="ContainerPort">0 when Coolify forwards it through a proxy of its own: it is the workload's main port then.</param>
public sealed record FormerPort(int HostPort, int ContainerPort, bool Loopback);

/// <summary>One address of a site, for requests through the proxy.</summary>
/// <param name="InnerPath">The path the application itself sees: the proxy may take the prefix off.</param>
public sealed record HandoverSite(string Scheme, string Host, string Path, string InnerPath = "/");

/// <summary>One <c>reverse_proxy</c> of a site in the labels of a container.</summary>
/// <param name="Key">Its label key.</param>
public sealed record HandoverRoute(string Key, int Port, HandoverSite? Site);

/// <summary>What stands in for one routed container: the bridge that forwards to Aethera and the guard that takes Coolify's copies out of rotation.</summary>
public sealed record HandoverPair(
    FormerContainer Former, string BridgeName, string GuardName, string Target, IReadOnlyList<int> Ports, IReadOnlyDictionary<string, string> BridgeLabels,
    IReadOnlyDictionary<string, string> GuardLabels, IReadOnlyList<string> Networks, IReadOnlyList<HandoverRoute> Routes)
{
    public string LeaveName => GuardName.Replace("-guard-", "-leave-", StringComparison.Ordinal);

    public IReadOnlyList<HandoverSite> Sites { get; } = [.. Routes.Select(r => r.Site).OfType<HandoverSite>().Distinct()];
}

/// <summary>What a server's containers say about the handover of one application.</summary>
/// <param name="Blockers">Why a switch cannot be done now; empty = it can.</param>
/// <param name="DataBlocker">Set when Coolify's copy keeps data that cannot be copied, which the caller may choose to leave behind.</param>
/// <param name="ProxyPorts">The host ports of Coolify's proxy for HTTP and HTTPS.</param>
public sealed record HandoverPlan(
    HandoverState State, IReadOnlyList<FormerContainer> Former, IReadOnlyList<HandoverPair> Pairs, IReadOnlyList<string> Blockers, string? DataBlocker,
    IReadOnlyList<string> Warnings, (int Http, int Https) ProxyPorts)
{
    /// <summary>What a switch copies.</summary>
    public IReadOnlyList<DataVolume> Volumes { get; init; } = [];

    /// <summary>The ports Coolify publishes for this workload while its copy runs.</summary>
    public IReadOnlyList<FormerPort> Ports { get; init; } = [];

    /// <summary>Why Coolify's copy cannot get its visitors back now; null = it can.</summary>
    public string? RevertBlocker { get; init; }

    /// <summary>The container through which Coolify opens a database to the outside; it holds a port. Null when it does not run.</summary>
    public string? PortProxy { get; init; }
}

/// <summary>
/// Reads from the containers of a server how an application that was imported from Coolify can take its visitors over (ADR 0019). Pure: Docker is
/// the record of what was done, so nothing is stored and nothing can disagree with the server.
/// <para>
/// Coolify's Caddy builds its configuration from container labels and merges containers that describe the same site. The bridge carries the labels
/// of the former container, so it becomes one more upstream of the site. The guard adds an active health check on a port that only the bridge
/// answers, so Coolify's own copies leave the rotation while they still run, and stay out when Coolify starts one again.
/// </para>
/// </summary>
public static partial class HandoverPlanner
{
    public const string ProxyContainer = "coolify-proxy";
    public const int HealthPort = 47193;

    /// <summary>On the bridge and the guard: the application they belong to.</summary>
    public const string WorkloadLabel = "aethera.handover";

    /// <summary>On the bridge: every container of the application that Coolify ran, to be started again on the way back.</summary>
    public const string FormerLabel = "aethera.handover.former";

    /// <summary>How long visitors wait for an application whose data is being copied.</summary>
    public static readonly TimeSpan HoldTime = TimeSpan.FromMinutes(30);

    /// <summary>On the bridge of a compose application: the service it stands for.</summary>
    public const string ServiceLabel = "aethera.handover.service";

    private const string BridgeRole = "bridge";
    private const string GuardRole = "guard";
    private const string LeaveRole = "leave";

    [GeneratedRegex(@"\{\{\s*upstreams(?:\s+(?:https?|h2c))?(?:\s+(?<port>[0-9]{1,5}))?\s*\}\}")]
    private static partial Regex Upstreams();

    [GeneratedRegex(@"\A[0-9a-f]{64}\z")]
    private static partial Regex AnonymousVolume();

    [GeneratedRegex(@"\A(?<site>caddy(?:_[0-9]+)?)(?:\.(?<parents>.+))?\.(?:[0-9]+_)?reverse_proxy\z")]
    private static partial Regex ReverseProxyKey();

    /// <param name="deployed">The application runs in Aethera.</param>
    public static HandoverPlan Build(Workload workload, IReadOnlyList<DockerContainer> containers, bool deployed)
    {
        var id = workload.ImportedId ?? "";
        var mine = containers.Where(c => c.Labels.GetValueOrDefault(WorkloadLabel) == workload.Id.ToString()).ToList();
        var former = containers.Where(c => IsFormer(c, id)).OrderBy(c => c.Name, StringComparer.Ordinal).ToList();
        // A container Coolify replaced or removed since is gone; the names on the bridge are what the way back needs.
        var proxy = containers.FirstOrDefault(c => Name(c) == ProxyContainer);
        var bridges = mine.Count(c => c.Labels.GetValueOrDefault("aethera.role") == BridgeRole && c.State == ContainerRunState.Running);
        var guards = mine.Count(c => c.Labels.GetValueOrDefault("aethera.role") == GuardRole && c.State == ContainerRunState.Running);
        var copying = workload is { FormerContainers.Count: > 0, DataMovedAt: null };
        var state = copying ? HandoverState.Unfinished
            // Nothing left of it in Coolify on this server (ADR 0022): what runs here is all there is.
            : mine.Count == 0 && former.Count == 0 && deployed ? HandoverState.Aethera
            : mine.Count == 0 ? workload.DataMovedAt is null ? HandoverState.Coolify : HandoverState.Aethera
            : bridges > 0 && bridges == guards && mine.Count == bridges + guards ? HandoverState.Aethera : HandoverState.Unfinished;

        var described = former.Select(c => Describe(c, id)).ToList();
        var blockers = new List<string>();
        var warnings = new List<string>();
        var pairs = new List<HandoverPair>();
        var routed = described.Any(c => c.Routed);
        // Aethera's own proxy has the ports: there is no other one left to pass visitors on.
        var taken = PortTakeoverPlanner.HoldsPorts(containers, PortTakeoverPlanner.OwnProxy);
        if (!routed || taken)
        {
            // Nobody comes in through the proxy: a database, a worker. It takes its place by its name.
        }
        else if (proxy is null || proxy.State != ContainerRunState.Running)
        {
            blockers.Add("Coolify's proxy (coolify-proxy) does not run on this server.");
        }
        else if (!proxy.Image.Contains("caddy", StringComparison.OrdinalIgnoreCase))
        {
            blockers.Add("Coolify's proxy is not Caddy. Behind Traefik, applications can only be moved together, when Aethera takes ports 80 and 443 over.");
        }
        else
        {
            var suffix = workload.Id.ToString("N")[^12..];
            var compose = workload is Application { SourceKind: ApplicationSourceKind.Compose };
            foreach (var (container, info) in former.Zip(described).Where(x => x.Second.Routed))
            {
                var n = pairs.Count + 1;
                var networks = container.Networks.Select(x => x.Network).Intersect(proxy.Networks.Select(x => x.Network), StringComparer.Ordinal).ToList();
                if (networks.Count == 0)
                {
                    blockers.Add($"{info.Name} shares no network with Coolify's proxy.");
                    continue;
                }

                var target = compose ? $"{workload.Slug}-{info.Service ?? "?"}" : workload.Slug;
                var (bridge, guard, forwarded) = Labels(container.Labels);
                pairs.Add(new(info, $"aethera-bridge-{suffix}-{n}", $"aethera-guard-{suffix}-{n}", target, forwarded, bridge, guard, networks, Routes(container.Labels)));
            }
        }

        if (state == HandoverState.Aethera)
        {
            if (described.Any(c => c.Running))
                warnings.Add(workload is Application
                    ? "Coolify started its copy again (a deployment there does that). It gets no visitors, but it runs: switch off automatic deployments of this application in Coolify and stop it."
                    : "Coolify started its copy again, and what connects by name can reach either of the two. Stop it in Coolify.");
        }
        else
        {
            if (!deployed && workload is Application) blockers.Add("Deploy the application in Aethera first: it takes over once it runs there.");
            if (described.Count == 0) blockers.Add($"Coolify has no container of this {(workload is Application ? "application" : "service")} on this server.");
            else if (taken && routed && described.All(c => c.DataPaths.Count == 0))
                blockers.Add("Aethera has ports 80 and 443 now: give the application its domain and deploy it, and it gets its visitors.");
            else if (!routed && workload is Application && described.All(c => c.DataPaths.Count == 0)) blockers.Add("Coolify's proxy sends no visitors to this application: there is nothing to switch. Stop it in Coolify when you no longer need it.");
            if (deployed && workload is Application && described.Any(c => c.Running))
                warnings.Add("Both copies run now. Background jobs and queue workers of this application run twice until you switch.");
        }

        var volumes = new List<DataVolume>();
        var stuck = new List<string>();
        if (state != HandoverState.Aethera)
        {
            foreach (var (container, info) in former.Zip(described))
                foreach (var m in container.Mounts.Where(IsData).OrderBy(m => m.Target, StringComparer.Ordinal))
                {
                    if (m.Type == MountKind.Volume && VolumeHere(workload, info.Service, m.Target, containers) is { } target)
                        volumes.Add(new(info.Name, info.Service, m.Target, m.Source, target));
                    else if (m.Type == MountKind.Bind)
                        stuck.Add($"{info.Name} ({m.Target}, the folder {m.Source})");
                    else if (!AnonymousVolume().IsMatch(m.Source))
                        stuck.Add($"{info.Name} ({m.Target}: no volume here has that path)");
                }

            foreach (var shared in containers.Where(c => c.State == ContainerRunState.Running && !former.Contains(c)
                                                         && c.Mounts.Any(m => m.Type == MountKind.Volume && !m.ReadOnly && volumes.Any(v => v.Source == m.Source))))
                warnings.Add($"{Name(shared)} writes to the same volume and is not part of this move: what it writes afterwards stays in Coolify's volume.");
        }

        var dataBlocker = stuck.Count == 0 ? null : $"Coolify's copy keeps data on the server that is not in Aethera and cannot be copied: {string.Join("; ", stuck)}.";
        var portProxy = containers.FirstOrDefault(c => IsPortProxy(c, id) && c.State == ContainerRunState.Running);
        return new(state, described, pairs, blockers, dataBlocker, warnings, (Published(proxy, 80), Published(proxy, 443)))
        {
            RevertBlocker = described.Count == 0 ? "Coolify's copy no longer exists." : routed && taken
                ? "Aethera has ports 80 and 443 now, so Coolify's copy would get no visitors. Give the ports back to Coolify's proxy first (Servers > Settings)." : null,
            Volumes = [.. volumes.DistinctBy(v => (v.Source, v.Target))], PortProxy = portProxy is null ? null : Name(portProxy),
            Ports =
            [
                .. (portProxy is null ? [] : HostPorts(portProxy).Select(p => new FormerPort(p.HostPort, 0, p.HostIp == "127.0.0.1")))
                    .Concat(former.Where(c => c.State == ContainerRunState.Running).SelectMany(HostPorts).Select(p => new FormerPort(p.HostPort, p.ContainerPort, p.HostIp == "127.0.0.1")))
                    .DistinctBy(p => p.HostPort).OrderBy(p => p.HostPort),
            ],
        };
    }

    private static IEnumerable<PortMappingSpec> HostPorts(DockerContainer c) => c.Ports.Where(p => p.HostPort > 0 && p.Protocol != PortProtocolKind.Udp);

    /// <summary>The nginx with which Coolify opens a database to the outside.</summary>
    private static bool IsPortProxy(DockerContainer c, string id) => id.Length > 0 && Name(c) == id + "-proxy" && !c.Labels.ContainsKey("aethera.managed");

    /// <summary>A place where a container keeps something: a writable volume or folder.</summary>
    internal static bool IsData(VolumeMountSpec m) =>
        m.Type is MountKind.Volume or MountKind.Bind && !m.ReadOnly && !m.Source.EndsWith("docker.sock", StringComparison.Ordinal);

    /// <summary>The Docker volume this workload mounts at <paramref name="path"/>. Compose names its volumes itself, so its containers are asked.</summary>
    private static string? VolumeHere(Workload workload, string? service, string path, IReadOnlyList<DockerContainer> containers)
    {
        bool Same(string other) => other.TrimEnd('/') == path.TrimEnd('/');
        return workload is Application { SourceKind: ApplicationSourceKind.Compose }
            ? Own(workload, containers).Where(c => c.Labels.GetValueOrDefault("com.docker.compose.service") == service).SelectMany(c => c.Mounts)
                .FirstOrDefault(m => m.Type == MountKind.Volume && !m.ReadOnly && Same(m.Target))?.Source
            : workload.Volumes.FirstOrDefault(v => string.IsNullOrEmpty(v.HostPath) && !v.ReadOnly && Same(v.MountPath)) is { } volume
                ? VolumeNames.DockerName(workload.Slug, workload.Id, volume.Name) : null;
    }

    /// <summary>The containers of the workload here, running or not, without those of previews.</summary>
    public static IEnumerable<DockerContainer> Own(Workload workload, IReadOnlyList<DockerContainer> containers) =>
        containers.Where(c => c.Labels.GetValueOrDefault("aethera.workload") == workload.Id.ToString() && !c.Labels.ContainsKey("aethera.preview"));

    /// <summary>
    /// Coolify still runs a copy that keeps data. Until that data has moved the former host name belongs to it: a copy here that is empty must not
    /// answer to it.
    /// </summary>
    public static bool KeepsData(string id, IReadOnlyList<DockerContainer> containers) =>
        containers.Any(c => c.State == ContainerRunState.Running && IsFormer(c, id) && c.Mounts.Any(IsData));

    /// <summary>The containers of the copy in Coolify, running or not, and the compose service each runs.</summary>
    public static IEnumerable<(DockerContainer Container, string? Service)> FormerOf(string id, IReadOnlyList<DockerContainer> containers) =>
        containers.Where(c => IsFormer(c, id)).Select(c => (c, Describe(c, id).Service));

    /// <summary>A container Coolify runs for this resource itself, not for a pull request.</summary>
    private static bool IsFormer(DockerContainer c, string id)
    {
        if (id.Length == 0 || c.Labels.ContainsKey("aethera.managed")) return false;
        if (c.Labels.GetValueOrDefault("coolify.pullRequestId") is { Length: > 0 } pr && pr != "0") return false;
        if (c.Labels.GetValueOrDefault("coolify.managed") != "true" || IsPortProxy(c, id)) return false;
        return c.Labels.GetValueOrDefault("coolify.applicationUuid") == id || c.Labels.GetValueOrDefault("coolify.serviceUuid") == id
               || Name(c).Split('-').Contains(id, StringComparer.Ordinal);
    }

    private static FormerContainer Describe(DockerContainer c, string id)
    {
        var name = Name(c);
        // <uuid>-<time> for one container, <service>-<uuid>[-<time>] for the services of a compose file.
        var at = name.IndexOf("-" + id, StringComparison.Ordinal);
        var service = at > 0 ? name[..at] : null;
        var data = c.Mounts.Where(IsData).Select(m => m.Target).Order(StringComparer.Ordinal).ToList();
        return new(name, service, c.Image, c.State == ContainerRunState.Running, c.Labels.Any(l => IsRoute(l.Key, l.Value)), data);
    }

    private static bool IsRoute(string key, string value) => ReverseProxyKey().IsMatch(key) && Upstreams().IsMatch(value);

    private static int PortOf(string upstreams) =>
        Upstreams().Match(upstreams).Groups["port"] is { Success: true } p ? int.Parse(p.Value, CultureInfo.InvariantCulture) : 80;

    private static (Dictionary<string, string> Bridge, Dictionary<string, string> Guard, List<int> Ports) Labels(IReadOnlyDictionary<string, string> source)
    {
        var bridge = source.Where(l => IsCaddy(l.Key)).ToDictionary(l => l.Key, l => l.Value, StringComparer.Ordinal);
        var guard = new Dictionary<string, string>(StringComparer.Ordinal);
        var ports = new SortedSet<int>();
        foreach (var (key, value) in source.Where(l => IsRoute(l.Key, l.Value)).ToList())
        {
            ports.Add(PortOf(value));
            // A connection the bridge refuses, because it is leaving, is tried on another copy, and the refusal remembered for a while.
            bridge[key + ".lb_try_duration"] = "10s";
            bridge[key + ".fail_duration"] = "60s";

            AddCheck(guard, source, key, "/", HealthPort, TimeSpan.FromSeconds(2));
        }

        return (bridge, guard, [.. ports]);
    }

    /// <summary>An active health check of the site: the same blocks as the site has, down to the <c>reverse_proxy</c>, so that Caddy merges it in.</summary>
    private static void AddCheck(Dictionary<string, string> labels, IReadOnlyDictionary<string, string> site, string key, string uri, int port, TimeSpan timeout)
    {
        for (var dot = key.IndexOf('.', StringComparison.Ordinal); dot > 0; dot = key.IndexOf('.', dot + 1))
            if (site.TryGetValue(key[..dot], out var parent)) labels[key[..dot]] = parent;
        labels[key] = "";
        labels[key + ".health_uri"] = uri;
        labels[key + ".health_port"] = port.ToString(CultureInfo.InvariantCulture);
        labels[key + ".health_interval"] = "1s";
        labels[key + ".health_timeout"] = $"{timeout.TotalSeconds:0}s";
    }

    private static bool IsCaddy(string key) => key.StartsWith("caddy", StringComparison.Ordinal);

    private static List<HandoverRoute> Routes(IReadOnlyDictionary<string, string> labels)
    {
        var routes = new List<HandoverRoute>();
        foreach (var (key, value) in labels.Where(l => IsRoute(l.Key, l.Value)))
        {
            HandoverSite? site = null;
            var match = ReverseProxyKey().Match(key);
            var path = match.Groups["parents"].Success && labels.TryGetValue($"{match.Groups["site"].Value}.{match.Groups["parents"].Value}", out var matcher) && matcher.StartsWith('/')
                ? matcher.TrimEnd('*') : "/";
            // "http://a, https://a" is one site on both; https is what visitors end up on.
            var address = labels.GetValueOrDefault(match.Groups["site"].Value, "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .OrderByDescending(a => a.StartsWith("https://", StringComparison.OrdinalIgnoreCase)).FirstOrDefault();
            if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Host.Length > 0 && !uri.Host.Contains('*', StringComparison.Ordinal))
                site = new(uri.Scheme, uri.Host, path.Length == 0 ? "/" : path, match.Groups["parents"].Value.Contains("handle_path", StringComparison.Ordinal) || path.Length == 0 ? "/" : path);
            routes.Add(new(key, PortOf(value), site));
        }

        return routes;
    }

    private static int Published(DockerContainer? proxy, int port) =>
        proxy?.Ports.FirstOrDefault(p => p.ContainerPort == port && p.HostPort > 0 && p.Protocol != PortProtocolKind.Udp)?.HostPort ?? port;

    /// <summary>The running container of the application here that takes over from <paramref name="pair"/>, null when there is none.</summary>
    public static DockerContainer? Successor(Workload workload, HandoverPair pair, IReadOnlyList<DockerContainer> containers) =>
        Own(workload, containers).FirstOrDefault(c => c.State == ContainerRunState.Running
            && (workload is not Application { SourceKind: ApplicationSourceKind.Compose } || c.Labels.GetValueOrDefault("com.docker.compose.service") == pair.Former.Service));

    internal static string Name(DockerContainer c) => c.Name.TrimStart('/');

    /// <summary>The container of the bridge. <paramref name="image"/> is the agent's, whose binary is the forwarder.</summary>
    /// <param name="hold">The application here does not run yet: visitors wait for it, up to <see cref="HoldTime"/>.</param>
    public static ContainerSpec BridgeSpec(Workload workload, HandoverPair pair, IEnumerable<string> former, string image, bool hold = false) =>
        Spec(workload, pair.BridgeName, image, BridgeRole,
            [
                "bridge", "--target", pair.Target, "--ports", string.Join(',', pair.Ports), "--health-port", HealthPort.ToString(CultureInfo.InvariantCulture),
                "--grace", "30s", // a deployment here replaces the container behind it
                .. hold ? (IEnumerable<string>)["--hold", $"{HoldTime.TotalMinutes:0}m"] : [],
            ],
            pair.BridgeLabels, new Dictionary<string, string> { [FormerLabel] = string.Join(',', former), [ServiceLabel] = pair.Former.Service ?? "" })
        with { Networks = [.. pair.Networks.Append(DeploymentPlanBuilder.EnvironmentNetwork(workload.EnvironmentId)).Distinct().Select(n => new NetworkAttachmentSpec(n))] };

    public static ContainerSpec GuardSpec(Workload workload, HandoverPair pair, string image) =>
        Spec(workload, pair.GuardName, image, GuardRole, ["bridge", "--health-port", HealthPort.ToString(CultureInfo.InvariantCulture)], pair.GuardLabels, []);

    /// <summary>
    /// The opposite of the guard, for the way back: a check that Coolify's copy passes and the bridge fails as soon as it stops accepting, so the bridge is
    /// out of rotation before it goes. <paramref name="statuses"/> is what the copy answers to exactly this request. Without it a request can pick the
    /// bridge's address after it is gone: Caddy forgets refused connections when it loads a new configuration.
    /// </summary>
    public static ContainerSpec LeaveSpec(Workload workload, HandoverPair pair, IReadOnlyDictionary<HandoverRoute, int> statuses, string image)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (route, status) in statuses)
        {
            AddCheck(labels, pair.BridgeLabels, route.Key, route.Site!.InnerPath, route.Port, TimeSpan.FromSeconds(5));
            labels[route.Key + ".health_status"] = status.ToString(CultureInfo.InvariantCulture);
            labels[route.Key + ".health_headers.Host"] = route.Site.Host;
        }

        return Spec(workload, pair.LeaveName, image, LeaveRole, ["bridge", "--health-port", HealthPort.ToString(CultureInfo.InvariantCulture)], labels, []);
    }

    private static ContainerSpec Spec(
        Workload workload, string name, string image, string role, IReadOnlyList<string> command, IReadOnlyDictionary<string, string> copied, Dictionary<string, string> own)
    {
        var labels = new Dictionary<string, string>(copied, StringComparer.Ordinal)
        {
            ["aethera.managed"] = "true", ["aethera.role"] = role, [WorkloadLabel] = workload.Id.ToString(),
        };
        foreach (var (k, v) in own) labels[k] = v;
        return new ContainerSpec(image, name)
        {
            Entrypoint = ["aethera-agent"], Command = command, Labels = labels, User = "65534:65534", ReadOnlyRootFs = true, CapDrop = ["ALL"],
            RestartPolicy = new RestartPolicySpec(RestartPolicyKind.UnlessStopped), StopTimeout = TimeSpan.FromSeconds(30),
            Resources = new ResourceLimitsSpec(MemoryLimitBytes: 64L << 20, PidsLimit: 256),
        };
    }
}
