using System.Globalization;
using System.Text.RegularExpressions;
using Aethera.Domain;
using Aethera.Domain.Transport;

namespace Aethera.Infrastructure.Handover;

/// <summary>Which proxy has ports 80 and 443 of a server (ADR 0021).</summary>
public enum PortHolder
{
    /// <summary>There is no proxy of Coolify on the server: nothing to take over.</summary>
    None = 0,

    Coolify = 1,
    Aethera = 2,
}

public enum SiteReadiness
{
    /// <summary>Aethera's proxy serves it as soon as it has the ports.</summary>
    Ready = 0,

    /// <summary>The application is here, but does not have this address yet: preparing adds it and deploys.</summary>
    Prepare = 1,

    /// <summary>It would stop working: its application is still in Coolify, or not one of Aethera's.</summary>
    Coolify = 2,
}

/// <summary>One address that Coolify's proxy serves.</summary>
/// <param name="Workload">The application here that it belongs to, whether or not it has moved.</param>
/// <param name="Reason">Why it is not ready.</param>
/// <param name="Route">What a domain here needs to serve it the same way. Null when it cannot be told.</param>
/// <param name="CertificateUntil">When the certificate that is taken over ends; null when Coolify's proxy has none for it.</param>
public sealed record TakeoverSite(
    string Host, string Path, bool Https, SiteReadiness Readiness, Workload? Workload, string? Reason, SiteRoute? Route, DateTimeOffset? CertificateUntil);

/// <param name="Service">The compose service.</param>
/// <param name="StripPath">Coolify's proxy takes the path off before the application sees it.</param>
/// <param name="RedirectTo">The address only sends visitors on to this host.</param>
public sealed record SiteRoute(string? Service, int? Port, bool StripPath, string? RedirectTo);

public sealed record PortTakeoverPlan(PortHolder Holder, IReadOnlyList<TakeoverSite> Sites, IReadOnlyList<string> Blockers, IReadOnlyList<string> Warnings);

/// <summary>
/// Reads from the labels of a server's containers which sites Coolify's Caddy serves and whether Aethera's proxy can serve them instead (ADR 0021).
/// Pure, like <see cref="HandoverPlanner"/>.
/// </summary>
public static partial class PortTakeoverPlanner
{
    public const string OwnProxy = "aethera-traefik";

    [GeneratedRegex(@"\A(?<site>caddy(?:_[0-9]+)?)\z")]
    private static partial Regex SiteKey();

    [GeneratedRegex(@"\A(?<site>caddy(?:_[0-9]+)?)(?:\.(?<parents>.+))?\.(?:[0-9]+_)?reverse_proxy\z")]
    private static partial Regex ReverseProxyKey();

    [GeneratedRegex(@"\{\{\s*upstreams(?:\s+(?:https?|h2c))?(?:\s+(?<port>[0-9]{1,5}))?\s*\}\}")]
    private static partial Regex Upstreams();

    [GeneratedRegex(@"\Ahttps?://(?<host>[^/{}\s:]+)(?::(?:80|443))?\{uri\}")]
    private static partial Regex Redirect();

    /// <summary>The running container <paramref name="name"/> publishes port 80 or 443.</summary>
    public static bool HoldsPorts(IReadOnlyList<DockerContainer> containers, string name) =>
        containers.Any(c => HandoverPlanner.Name(c) == name && c.State == ContainerRunState.Running && c.Ports.Any(p => p.HostPort is 80 or 443 && p.Protocol != PortProtocolKind.Udp));

    /// <param name="workloads">What was imported to this server, with its domains.</param>
    /// <param name="served">The addresses (host, path) the live deployment of a workload has.</param>
    /// <param name="certificates">Null when the agent cannot list them.</param>
    public static PortTakeoverPlan Build(
        IReadOnlyList<DockerContainer> containers, IReadOnlyList<Workload> workloads, IReadOnlyDictionary<Guid, IReadOnlySet<(string Host, string Path)>> served,
        IReadOnlyList<ProxyCertificateInfo>? certificates, bool acmeAvailable)
    {
        var proxy = containers.FirstOrDefault(c => HandoverPlanner.Name(c) == HandoverPlanner.ProxyContainer);
        if (proxy is null) return new(PortHolder.None, [], [], []);
        var holder = HoldsPorts(containers, OwnProxy) ? PortHolder.Aethera : PortHolder.Coolify;

        var blockers = new List<string>();
        var warnings = new List<string>();
        if (holder == PortHolder.Aethera)
        {
            // The sites are still read: the way back has to work for them.
        }
        else if (!proxy.Image.Contains("caddy", StringComparison.OrdinalIgnoreCase))
            blockers.Add("Coolify's proxy is not Caddy: its sites and certificates cannot be taken over by themselves. Stop it, then move Aethera's proxy to 80 and 443 below.");
        else if (proxy.State != ContainerRunState.Running)
            blockers.Add("Coolify's proxy does not run. Move Aethera's proxy to 80 and 443 below.");
        if (certificates is null && holder == PortHolder.Coolify) blockers.Add("The agent of this server is too old to take ports over. Update it (Servers > Update agent).");

        var byId = workloads.ToDictionary(w => w.Id);
        var sites = new Dictionary<(string Host, string Path), TakeoverSite>();
        foreach (var container in containers.Where(c => c.State == ContainerRunState.Running && HandoverPlanner.Name(c) != HandoverPlanner.ProxyContainer))
        {
            var role = container.Labels.GetValueOrDefault("aethera.role");
            if (role is not null and not "bridge") continue; // a guard and its opposite repeat the site of a bridge
            Workload? workload = null;
            var moved = role == "bridge";
            string? service = null;
            if (moved)
            {
                if (!Guid.TryParse(container.Labels.GetValueOrDefault(HandoverPlanner.WorkloadLabel), out var id) || !byId.TryGetValue(id, out workload)) continue;
                service = BridgedService(workload, container);
            }
            else if (workloads.FirstOrDefault(w => HandoverPlanner.FormerOf(w.ImportedId ?? "", [container]).Any()) is { } former)
            {
                workload = former;
                service = former is Application { SourceKind: ApplicationSourceKind.Compose } ? HandoverPlanner.FormerOf(former.ImportedId!, [container]).First().Service : null;
            }

            foreach (var (host, path, https, route) in SitesOf(container.Labels, service))
            {
                var here = workload is not null && served.GetValueOrDefault(workload.Id)?.Contains((host, path)) == true;
                // A copy that runs here on an empty volume must not get the visitors of the one that has the data.
                var dataThere = !moved && workload is { DataMovedAt: null, ImportedId: { } importedId } && HandoverPlanner.KeepsData(importedId, containers);
                var (readiness, reason) = workload switch
                {
                    null => (SiteReadiness.Coolify, $"{HandoverPlanner.Name(container)} is not in Aethera."),
                    _ when dataThere => (SiteReadiness.Coolify, $"The data of {workload.Name} is still in Coolify: switch it to Aethera first."),
                    _ when here => (SiteReadiness.Ready, null),
                    _ when !moved => (SiteReadiness.Coolify, $"{workload.Name} is still in Coolify: switch it to Aethera first."),
                    _ when host.StartsWith("*.", StringComparison.Ordinal) => (SiteReadiness.Coolify, "A wildcard needs a DNS provider: add the domain by hand."),
                    _ => (SiteReadiness.Prepare, (string?)$"{workload.Name} does not have this address here yet."),
                };
                if (sites.TryGetValue((host, path), out var known) && known.Readiness <= readiness) continue; // the bridge decides, not the copy it replaces
                sites[(host, path)] = new(host, path, https, readiness, workload, reason, route, https ? CertificateFor(host, certificates) : null);
                if (here && !moved)
                    warnings.Add($"{workload!.Name} still runs in Coolify too. It gets no visitors after the switch: stop it there.");
            }
        }

        var list = sites.Values.OrderBy(s => s.Host, StringComparer.Ordinal).ThenBy(s => s.Path, StringComparer.Ordinal).ToList();
        if (holder == PortHolder.Aethera) return new(holder, list, [], []);
        if (!acmeAvailable && list.Any(s => s.Https))
            blockers.Add("Enter an email for Let's Encrypt first (Settings > System): without one Aethera's proxy cannot use or renew certificates.");
        foreach (var site in list.Where(s => s.Https && s.CertificateUntil is null && s.Readiness != SiteReadiness.Coolify && certificates is not null))
            warnings.Add($"Coolify's proxy has no certificate for {site.Host}. One is requested after the switch; until it is there browsers warn.");
        var other = (certificates ?? []).SelectMany(c => c.Names).Distinct(StringComparer.Ordinal).Where(n => list.All(s => s.Host != n)).Order(StringComparer.Ordinal).ToList();
        if (other.Count > 0)
            warnings.Add($"Coolify's proxy also has certificates for {string.Join(", ", other)}. If one of them is Coolify's own address, use http://<server>:8000 afterwards.");
        return new(PortHolder.Coolify, list, blockers, [.. warnings.Distinct(StringComparer.Ordinal)]);
    }

    /// <summary>The bridge forwards to <c>&lt;slug&gt;-&lt;service&gt;</c> for a compose application.</summary>
    private static string? BridgedService(Workload workload, DockerContainer bridge)
    {
        if (workload is not Application { SourceKind: ApplicationSourceKind.Compose }) return null;
        return bridge.Labels.GetValueOrDefault(HandoverPlanner.ServiceLabel);
    }

    private static DateTimeOffset? CertificateFor(string host, IReadOnlyList<ProxyCertificateInfo>? certificates)
    {
        var parent = host.IndexOf('.', StringComparison.Ordinal) is var dot and > 0 ? "*" + host[dot..] : host;
        return certificates?.Where(c => c.Names.Contains(host) || c.Names.Contains(parent)).Select(c => (DateTimeOffset?)c.NotAfter).Max();
    }

    private static IEnumerable<(string Host, string Path, bool Https, SiteRoute? Route)> SitesOf(IReadOnlyDictionary<string, string> labels, string? service)
    {
        foreach (var (key, value) in labels)
        {
            if (!SiteKey().IsMatch(key)) continue;
            // "http://a, https://a" is one site on both; https is what visitors end up on. A bare name is https in Caddy.
            var hosts = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var address in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var http = address.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
                var rest = address.Contains("://", StringComparison.Ordinal) ? address[(address.IndexOf("://", StringComparison.Ordinal) + 3)..] : address;
                var host = rest.Split('/', ':')[0].ToLowerInvariant();
                if (host.Contains('.', StringComparison.Ordinal)) hosts[host] = hosts.GetValueOrDefault(host) || !http;
            }

            var redirect = labels.GetValueOrDefault(key + ".redir") is { } redir && Redirect().Match(redir) is { Success: true } to ? to.Groups["host"].Value.ToLowerInvariant() : null;
            var routes = labels.Select(l => (Match: ReverseProxyKey().Match(l.Key), l.Value)).Where(l => l.Match.Success && l.Match.Groups["site"].Value == key && Upstreams().IsMatch(l.Value)).ToList();
            foreach (var (host, https) in hosts)
            {
                if (redirect is not null && redirect != host)
                {
                    yield return (host, "/", https, new(service, null, false, redirect));
                    continue;
                }

                foreach (var (match, upstreams) in routes)
                {
                    var parents = match.Groups["parents"].Value;
                    var path = labels.GetValueOrDefault($"{key}.{parents}") is { } matcher && matcher.StartsWith('/') ? matcher.TrimEnd('*').TrimEnd('/') : "";
                    var port = Upstreams().Match(upstreams).Groups["port"] is { Success: true } p ? int.Parse(p.Value, CultureInfo.InvariantCulture) : 80;
                    yield return (host, path.Length == 0 ? "/" : path, https, new(service, port, path.Length > 0 && parents.Contains("handle_path", StringComparison.Ordinal), null));
                }
            }
        }
    }
}
