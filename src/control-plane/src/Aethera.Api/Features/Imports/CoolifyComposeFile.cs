using System.Globalization;
using Aethera.Api.Features.Resources.Trust;
using YamlDotNet.RepresentationModel;

namespace Aethera.Api.Features.Imports;

/// <summary>A compose file of Coolify as Aethera runs it, and what was changed on the way.</summary>
/// <param name="Services">The names of its services, in file order.</param>
/// <param name="PublishedPorts">The host ports the original file publishes (<c>8087:8086</c>).</param>
public sealed record CoolifyComposeResult(
    string Content, IReadOnlyList<string> Services, IReadOnlyList<string> Images, IReadOnlyList<string> PublishedPorts, IReadOnlyList<string> Warnings);

/// <summary>
/// Coolify's one-click services are compose files with a few extensions of its own. This removes what only means something to Coolify
/// (routing labels, container names, <c>exclude_from_hc</c>, files written from the YAML), declares the volumes and networks Coolify
/// declares by itself, and keeps the rest as it is.
/// </summary>
public static class CoolifyComposeFile
{
    private static readonly string[] CoolifyLabels = ["traefik.", "caddy", "coolify."];

    /// <param name="keepPorts">Leave the published host ports in. Off, because Coolify still holds them on the same server.</param>
    /// <exception cref="ComposeInvalidException">Not a compose file, or too large or complex.</exception>
    public static CoolifyComposeResult Convert(string content, bool keepPorts)
    {
        ComposeInspector.Analyze(content, []); // refuses what cannot be read, and a YAML bomb, before a tree is built
        var stream = new YamlStream();
        stream.Load(new StringReader(content));
        var root = (YamlMappingNode)stream.Documents[0].RootNode;
        var warnings = new List<string>();
        var names = new List<string>();
        var images = new List<string>();
        var ports = new List<string>();
        var volumeNames = new List<string>();
        var networkNames = new List<string>();

        foreach (var (key, value) in ((YamlMappingNode)root.Children[new YamlScalarNode("services")]).Children)
        {
            var name = ((YamlScalarNode)key).Value ?? "";
            names.Add(name);
            if (value is not YamlMappingNode service) continue;
            if (Child(service, "image") is YamlScalarNode { Value: { Length: > 0 } image }) images.Add(image);

            Remove(service, "container_name");
            Remove(service, "exclude_from_hc");
            RemoveLabels(service);

            if (Child(service, "ports") is YamlSequenceNode published)
            {
                ports.AddRange(published.Children.Select(PortText).OfType<string>());
                if (!keepPorts) Remove(service, "ports");
            }

            if (Child(service, "volumes") is YamlSequenceNode volumes) CheckVolumes(name, volumes, volumeNames, warnings);
            networkNames.AddRange(Child(service, "networks") switch
            {
                YamlSequenceNode list => list.Children.OfType<YamlScalarNode>().Select(n => n.Value ?? ""),
                YamlMappingNode map => map.Children.Keys.OfType<YamlScalarNode>().Select(n => n.Value ?? ""),
                _ => [],
            });
        }

        Declare(root, "volumes", volumeNames);
        Declare(root, "networks", networkNames.Where(n => n != "default"));

        var writer = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        stream.Save(writer, assignAnchors: false);
        // YamlStream ends a document with "...", which says nothing in a file of one document.
        var text = writer.ToString().TrimEnd();
        if (text.EndsWith("\n...", StringComparison.Ordinal)) text = text[..^4];
        return new(text + "\n", names, images, ports, warnings);
    }

    /// <summary>Adds what the services use and the file does not declare: its templates leave that to Coolify, Docker Compose refuses it.</summary>
    private static void Declare(YamlMappingNode root, string section, IEnumerable<string> names)
    {
        var missing = names.Where(n => n.Length > 0 && !n.Contains('$', StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).ToList();
        if (Child(root, section) is not YamlMappingNode declared)
        {
            if (missing.Count == 0) return;
            Remove(root, section); // "volumes:" with nothing below it
            root.Children.Add(new YamlScalarNode(section), declared = new YamlMappingNode());
        }

        foreach (var name in missing.Where(n => Child(declared, n) is null)) declared.Children.Add(new YamlScalarNode(name), new YamlMappingNode());
    }

    private static void RemoveLabels(YamlMappingNode service)
    {
        bool Foreign(YamlNode? label) =>
            label is YamlScalarNode { Value: { } text } && CoolifyLabels.Any(p => text.StartsWith(p, StringComparison.OrdinalIgnoreCase));

        switch (Child(service, "labels"))
        {
            case YamlSequenceNode list:
                foreach (var label in list.Children.Where(Foreign).ToList()) list.Children.Remove(label);
                if (list.Children.Count == 0) Remove(service, "labels");
                break;
            case YamlMappingNode map:
                foreach (var label in map.Children.Keys.Where(Foreign).ToList()) map.Children.Remove(label);
                if (map.Children.Count == 0) Remove(service, "labels");
                break;
        }
    }

    private static void CheckVolumes(string service, YamlSequenceNode volumes, List<string> names, List<string> warnings)
    {
        foreach (var volume in volumes.Children.ToList())
        {
            if (volume is YamlMappingNode map)
            {
                var target = (Child(map, "target") as YamlScalarNode)?.Value ?? "?";
                if (Child(map, "content") is not null)
                {
                    volumes.Children.Remove(volume);
                    warnings.Add($"The file {target} of '{service}' is written by Coolify from its own settings and was left out: put it in the image or in a volume.");
                    continue;
                }

                foreach (var extension in new[] { "is_directory", "isDirectory" }) Remove(map, extension);
                if ((Child(map, "source") as YamlScalarNode)?.Value is not { Length: > 0 } source) continue;
                if (!IsPath(source)) names.Add(source);
                else warnings.Add($"'{service}' uses the server's folder {source} at {target}: copy its files yourself.");
            }
            else if (volume is YamlScalarNode { Value: { } text } && text.Split(':') is { Length: > 1 } parts) // one part is an anonymous volume
            {
                if (IsPath(parts[0]))
                {
                    warnings.Add($"'{service}' uses the server's folder {parts[0]}: copy its files yourself.");
                    continue;
                }

                // Coolify accepts "app_data/logs:/logs" and makes a volume of it; Docker allows no slash in a name.
                var name = parts[0].Contains('$', StringComparison.Ordinal) ? parts[0] : parts[0].Trim('/').Replace('/', '-');
                if (name != parts[0]) ((YamlScalarNode)volume).Value = string.Join(':', parts.Skip(1).Prepend(name));
                names.Add(name);
            }
        }

        static bool IsPath(string source) => source.StartsWith('/') || source.StartsWith('.') || source.StartsWith('~');
    }

    /// <summary>The published form of a port (<c>8087:8086</c>), null when only the container's side is given.</summary>
    private static string? PortText(YamlNode node) => node switch
    {
        YamlScalarNode { Value: { } text } when text.Contains(':', StringComparison.Ordinal) => text,
        YamlMappingNode map when (Child(map, "published") as YamlScalarNode)?.Value is { Length: > 0 } host => $"{host}:{(Child(map, "target") as YamlScalarNode)?.Value}",
        _ => null,
    };

    private static YamlNode? Child(YamlMappingNode map, string key) => map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static void Remove(YamlMappingNode map, string key) => map.Children.Remove(new YamlScalarNode(key));
}
