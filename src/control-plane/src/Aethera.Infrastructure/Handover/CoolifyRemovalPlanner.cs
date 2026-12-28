using System.Text.RegularExpressions;
using Aethera.Domain;
using Aethera.Domain.Transport;

namespace Aethera.Infrastructure.Handover;

public enum CoolifyResourceState
{
    /// <summary>It runs in Aethera, with its data. The containers in Coolify are only the way back.</summary>
    Moved = 0,

    /// <summary>Stopped, without data: nothing is lost.</summary>
    Idle = 1,

    /// <summary>Somebody may still use it: it runs only in Coolify, or not in Aethera at the moment.</summary>
    Active = 2,

    /// <summary>Stopped, with data that is not in Aethera.</summary>
    Unmoved = 3,
}

/// <summary>An application, service or database of Coolify, with every container that belongs to it.</summary>
/// <param name="Id">Its identifier in Coolify.</param>
public sealed record CoolifyResource(string Id, string Name, Workload? Workload, CoolifyResourceState State, string? Reason, IReadOnlyList<DockerContainer> Containers)
{
    /// <summary>Removing it loses something: it has to be named.</summary>
    public bool NeedsConsent => State is CoolifyResourceState.Active or CoolifyResourceState.Unmoved;
}

/// <param name="Owner">What it belongs to, for people.</param>
/// <param name="ResourceId">Null for a volume of Coolify itself.</param>
public sealed record CoolifyVolume(string Name, string Path, string Owner, string? ResourceId);

/// <param name="Disconnect">Containers of Aethera that stand in it for their copy in Coolify.</param>
public sealed record CoolifyNetwork(string Name, IReadOnlyList<string> Disconnect);

public sealed record CoolifyRemovalPlan(
    bool Present, IReadOnlyList<CoolifyResource> Resources, IReadOnlyList<DockerContainer> Platform, IReadOnlyList<DockerContainer> Helpers,
    IReadOnlyList<CoolifyVolume> Volumes, IReadOnlyList<CoolifyNetwork> Networks, IReadOnlyList<string> Folders, IReadOnlyList<string> Blockers, IReadOnlyList<string> Warnings);

/// <summary>
/// Sorts what is on a server into what belongs to Coolify and what does not, and says what would be lost with it (ADR 0022). Pure. Whatever is not
/// recognised as Coolify's is left alone.
/// </summary>
public static partial class CoolifyRemovalPlanner
{
    [GeneratedRegex(@"\Acoolify(?:-(?:db|redis|realtime|sentinel|proxy))?\z")]
    private static partial Regex PlatformName();

    [GeneratedRegex(@"(?:\A|/)coolify-helper(?::|\z)")]
    private static partial Regex HelperImage();

    /// <summary>Coolify's identifiers: 24 lower-case letters and digits.</summary>
    [GeneratedRegex(@"(?<![a-z0-9])[a-z0-9]{24}(?![a-z0-9])")]
    private static partial Regex Identifier();

    /// <summary>The order the platform goes in: first what starts other containers, last what the rest needs.</summary>
    private static readonly string[] PlatformOrder = ["coolify", "coolify-sentinel", "coolify-realtime", "coolify-redis", "coolify-db", "coolify-proxy"];

    public static bool IsPlatform(DockerContainer c) => !Ours(c) && (PlatformName().IsMatch(HandoverPlanner.Name(c)) || HelperImage().IsMatch(c.Image));

    private static bool Ours(DockerContainer c) => c.Labels.ContainsKey("aethera.managed");

    /// <param name="workloads">What was imported to this server.</param>
    public static CoolifyRemovalPlan Build(IReadOnlyList<DockerContainer> containers, IReadOnlyList<Workload> workloads)
    {
        var platform = containers.Where(IsPlatform).OrderBy(c => Array.IndexOf(PlatformOrder, HandoverPlanner.Name(c)) is var at and >= 0 ? at : 1).ToList();
        var helpers = containers.Where(c => c.Labels.ContainsKey(HandoverPlanner.WorkloadLabel)).ToList();

        var known = workloads.Where(w => w.ImportedId is not null).GroupBy(w => w.ImportedId!).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var groups = containers.Where(c => !Ours(c) && !IsPlatform(c) && c.Labels.GetValueOrDefault("coolify.managed") == "true")
            .GroupBy(c => ResourceId(c, known.Keys)).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        // The nginx that opens a database to the outside has no label, only the name.
        foreach (var c in containers.Where(c => !Ours(c) && !IsPlatform(c) && !c.Labels.ContainsKey("coolify.managed")))
            if (HandoverPlanner.Name(c) is var name && name.EndsWith("-proxy", StringComparison.Ordinal) && name[..^6] is var id && (groups.ContainsKey(id) || known.ContainsKey(id)))
                (groups.TryGetValue(id, out var group) ? group : groups[id] = []).Add(c);

        var portsHeld = PortTakeoverPlanner.HoldsPorts(containers, HandoverPlanner.ProxyContainer);
        var resources = groups.Select(g => Judge(g.Key, g.Value, known.GetValueOrDefault(g.Key), containers, portsHeld))
            .OrderByDescending(r => r.State).ThenBy(r => r.Name, StringComparer.Ordinal).ToList();

        var going = platform.Concat(resources.SelectMany(r => r.Containers)).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var staying = containers.Where(c => !going.Contains(c.Id) && !helpers.Contains(c)).ToList();
        var warnings = new List<string>();
        var volumes = new List<CoolifyVolume>();
        foreach (var (container, owner, id) in platform.Select(c => (c, "Coolify", (string?)null)).Concat(resources.SelectMany(r => r.Containers.Select(c => (c, r.Name, (string?)r.Id)))))
            foreach (var mount in container.Mounts.Where(m => m.Type == MountKind.Volume))
            {
                if (volumes.Any(v => v.Name == mount.Source)) continue;
                if (staying.FirstOrDefault(c => c.Mounts.Any(m => m.Type == MountKind.Volume && m.Source == mount.Source)) is { } user)
                    warnings.Add($"The volume {mount.Source} is also used by {HandoverPlanner.Name(user)} and is left alone.");
                else volumes.Add(new(mount.Source, mount.Target, owner, id));
            }

        var networks = new List<CoolifyNetwork>();
        foreach (var name in containers.Where(c => going.Contains(c.Id)).SelectMany(c => c.Networks).Select(n => n.Network).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (name is "bridge" or "host" or "none" || name.StartsWith("aethera-", StringComparison.Ordinal)) continue;
            var others = staying.Where(c => c.Networks.Any(n => n.Network == name)).ToList();
            if (others.Where(c => !Ours(c)).Select(HandoverPlanner.Name).ToList() is { Count: > 0 } foreign)
                warnings.Add($"The network {name} is also used by {string.Join(", ", foreign)} and is left alone.");
            else networks.Add(new(name, [.. others.Select(HandoverPlanner.Name)]));
        }

        var folders = resources.SelectMany(r => r.Containers).SelectMany(c => c.Mounts).Where(m => m.Type == MountKind.Bind && HandoverPlanner.IsData(m)).Select(m => m.Source)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        List<string> blockers = portsHeld
            ? ["Coolify's proxy still has ports 80 and 443: take them over first, or every site on this server goes offline."] : [];
        return new(platform.Count + resources.Count > 0, resources, platform, helpers, volumes, networks, folders, blockers, warnings);
    }

    private static string ResourceId(DockerContainer c, IEnumerable<string> known)
    {
        foreach (var label in new[] { "coolify.applicationUuid", "coolify.serviceUuid", "coolify.databaseUuid" })
            if (c.Labels.GetValueOrDefault(label) is { Length: > 0 } uuid) return uuid;
        var name = HandoverPlanner.Name(c);
        return known.FirstOrDefault(id => name.Contains(id, StringComparison.Ordinal)) ?? (Identifier().Match(name) is { Success: true } m ? m.Value : name);
    }

    private static CoolifyResource Judge(string id, List<DockerContainer> group, Workload? workload, IReadOnlyList<DockerContainer> containers, bool portsHeld)
    {
        var name = workload?.Name ?? group.Select(c => c.Labels.GetValueOrDefault("coolify.resourceName") ?? c.Labels.GetValueOrDefault("coolify.name")).FirstOrDefault(n => !string.IsNullOrEmpty(n)) ?? id;
        CoolifyResource Is(CoolifyResourceState state, string? reason = null) => new(id, name, workload, state, reason, group);

        var running = group.Any(c => c.State is ContainerRunState.Running or ContainerRunState.Restarting or ContainerRunState.Paused);
        var data = group.Any(c => c.Mounts.Any(HandoverPlanner.IsData));
        if (workload is null)
            return running ? Is(CoolifyResourceState.Active, "It runs, and it is not in Aethera.")
                : data ? Is(CoolifyResourceState.Unmoved, "It is stopped and keeps data, and it is not in Aethera.") : Is(CoolifyResourceState.Idle, "It is stopped and is not in Aethera.");

        var here = HandoverPlanner.Own(workload, containers).Any(c => c.State == ContainerRunState.Running);
        var switched = HandoverPlanner.Build(workload, containers, deployed: true).State == HandoverState.Aethera;
        if (data && workload.DataMovedAt is null)
            return running && !switched ? Is(CoolifyResourceState.Active, "It runs in Coolify, and its data is only there: switch it to Aethera first.")
                : Is(CoolifyResourceState.Unmoved, "Its data was not copied to Aethera.");
        if (data && running)
            return Is(CoolifyResourceState.Active, "Coolify started it again after its data was copied. What was written there since is not in Aethera.");
        if (!here) return Is(CoolifyResourceState.Active, "It does not run in Aethera at the moment, and the copy in Coolify is the way back.");
        // Without data the copies are equal. Once Coolify's proxy has no ports, every visitor is here already.
        return switched || !running || !portsHeld ? Is(CoolifyResourceState.Moved) : Is(CoolifyResourceState.Active, "Its visitors still go to Coolify: switch it to Aethera first.");
    }
}
