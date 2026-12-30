using Aethera.Domain.Transport;

namespace Aethera.Infrastructure.Agents.Jobs;

/// <summary>What Aethera knows to be its own on a server, next to what carries its labels.</summary>
/// <param name="ImageRefs">The images of deployments on this server: <c>repository:tag</c> or <c>repository@digest</c>.</param>
/// <param name="Keep">Those of them a rollback needs.</param>
/// <param name="ComposeProjects">The compose projects of its applications, which <c>docker compose build</c> writes on the images it builds.</param>
/// <param name="ReleaseRepositories">The repositories of Aethera's own images, without a tag.</param>
public sealed record OwnThings(
    IReadOnlySet<string> ImageRefs, IReadOnlySet<string> Keep, IReadOnlySet<string> ComposeProjects, IReadOnlyList<string> ReleaseRepositories);

/// <summary>An image to remove, by the names that are Aethera's or by its id when it has none.</summary>
public sealed record OwnImage(DockerImage Image, IReadOnlyList<string> Names);

/// <summary>
/// The scheduled cleanup on a server that Aethera shares, with Coolify for example. Docker does not say who an unused image, network or build
/// cache belongs to, and the other platform may need it: Coolify's rollback is an unused image. So the choice is made the other way round: only
/// what is known to be Aethera's goes, and everything in doubt stays.
/// </summary>
public static class OwnLeftovers
{
    /// <summary>The compose project of Aethera itself (<c>deploy/docker-compose.prod.yml</c>).</summary>
    private const string Platform = "aethera";
    private const string ComposeProject = "com.docker.compose.project";

    /// <summary>The containers, running or not, that something else than Aethera created.</summary>
    public static IReadOnlyList<DockerContainer> Others(IReadOnlyList<DockerContainer> containers) =>
        containers.Where(c => !c.Labels.ContainsKey("aethera.managed") && c.Labels.GetValueOrDefault(ComposeProject) != Platform).ToList();

    /// <summary>Aethera's images that no container uses, no rollback needs and that are older than <paramref name="cutoff"/>.</summary>
    public static IReadOnlyList<OwnImage> Images(
        IReadOnlyList<DockerImage> images, IReadOnlyList<DockerContainer> containers, OwnThings own, DateTimeOffset? cutoff)
    {
        var used = containers.SelectMany(c => new[] { c.ImageId, c.Image }).Where(x => x.Length > 0).ToHashSet(StringComparer.Ordinal);
        var result = new List<OwnImage>();
        foreach (var image in images)
        {
            var tags = image.RepoTags.Where(t => t != "<none>:<none>").ToList();
            var names = tags.Concat(image.RepoDigests).ToList();
            if (image.ContainersUsing > 0 || used.Contains(image.Id) || names.Any(used.Contains) || own.Keep.Contains(image.Id) || names.Any(own.Keep.Contains)) continue;
            if (cutoff is { } limit && (image.CreatedAt is not { } created || created > limit)) continue;

            var built = image.Labels.ContainsKey("aethera.workload")
                        || (image.Labels.GetValueOrDefault(ComposeProject) is { } project && (project == Platform || own.ComposeProjects.Contains(project)));
            // Without a tag there is one thing to remove. With tags only Aethera's go: another platform may have given the same image a name.
            if (tags.Count == 0)
            {
                if (built || image.RepoDigests.Any(d => Known(d, own))) result.Add(new(image, [image.Id]));
            }
            else if (tags.Where(t => built || Known(t, own)).ToList() is { Count: > 0 } mine)
            {
                result.Add(new(image, mine));
            }
        }

        return result;
    }

    /// <summary>The networks of environments that no container is in, also none that is stopped: it could not start again.</summary>
    public static IReadOnlyList<DockerNetwork> Networks(IReadOnlyList<DockerNetwork> networks, IReadOnlyList<DockerContainer> containers, DateTimeOffset? cutoff)
    {
        var used = containers.SelectMany(c => c.Networks).Select(n => n.Network).ToHashSet(StringComparer.Ordinal);
        return networks.Where(n => n.Name.StartsWith("aethera-env-", StringComparison.Ordinal) && n.Endpoints.Count == 0 && !used.Contains(n.Name)
                                   && (cutoff is not { } limit || (n.CreatedAt is { } created && created <= limit))).ToList();
    }

    private static bool Known(string name, OwnThings own) =>
        own.ImageRefs.Contains(name)
        || own.ReleaseRepositories.Any(r => name.StartsWith(r + ":", StringComparison.Ordinal) || name.StartsWith(r + "@", StringComparison.Ordinal));
}
