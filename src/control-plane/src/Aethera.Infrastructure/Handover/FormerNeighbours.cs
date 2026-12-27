using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Engine.Deployments;
using Aethera.Infrastructure.Agents.Jobs;
using Aethera.Infrastructure.Jobs;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Aethera.Infrastructure.Handover;

/// <summary>
/// Lets an application that was imported from Coolify reach what it still uses there (ADR 0019). Its variables name a database by the container
/// name Coolify gave it; attaching that container to the environment's network makes the name resolve, without a restart and without changing
/// anything for the applications that already use it.
/// </summary>
public static class FormerNeighbours
{
    /// <summary>
    /// The running Coolify containers <paramref name="values"/> name, that are not in <paramref name="network"/> yet. <paramref name="replaced"/>
    /// holds the identifiers of what already runs here: attaching the old container too would make one name stand for two databases.
    /// </summary>
    public static IReadOnlyList<string> ToAttach(
        IReadOnlyList<DockerContainer> containers, IReadOnlyCollection<string> values, IReadOnlyCollection<string> replaced, string network) =>
        containers.Where(c => c.State == ContainerRunState.Running && c.Labels.GetValueOrDefault("coolify.managed") == "true" && !c.Labels.ContainsKey("aethera.managed"))
            .Select(c => (Container: c, Name: HandoverPlanner.Name(c)))
            // Coolify's identifiers are long and random: a value that holds one means it.
            .Where(x => x.Name.Length >= 16 && !x.Name.EndsWith("-proxy", StringComparison.Ordinal))
            .Where(x => values.Any(v => Names(v, x.Name)))
            .Where(x => !replaced.Any(id => x.Name == id || x.Name.EndsWith("-" + id, StringComparison.Ordinal)))
            .Where(x => x.Container.Networks.All(n => n.Network != network))
            .Select(x => x.Name).Order(StringComparer.Ordinal).ToList();

    /// <summary>The value holds the name as a whole host name, not as a part of a longer one.</summary>
    private static bool Names(string value, string name)
    {
        for (var at = value.IndexOf(name, StringComparison.Ordinal); at >= 0; at = value.IndexOf(name, at + 1, StringComparison.Ordinal))
        {
            var end = at + name.Length;
            if ((at == 0 || !Part(value[at - 1])) && (end == value.Length || !Part(value[end]))) return true;
        }

        return false;

        static bool Part(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';
    }

    /// <summary>
    /// Called by a deployment before the container starts. Best effort: an application that does not need it must still deploy. Returns the
    /// containers of the server, empty when they could not be read.
    /// </summary>
    internal static async Task<IReadOnlyList<DockerContainer>> AttachAsync(
        JobContext context, AetheraDbContext db, IServerTransportResolver resolver, Workload workload, Guid serverId, IReadOnlyCollection<string> values, CancellationToken ct)
    {
        if (workload.ImportedFrom != "coolify") return [];
        try
        {
            var listed = await resolver.ExecuteAsync<ContainerListCommand, IReadOnlyList<DockerContainer>>(
                serverId, new ContainerListCommand(), ServerJobSupport.Options(context, $"neighbours.list.{context.Attempt}"), ct);
            if (!listed.Outcome.Succeeded) return [];
            var containers = listed.Outcome.EnsureSucceeded();
            if (workload is not Application || values.Count == 0) return containers;

            var others = await db.Workloads.AsNoTracking()
                .Where(w => w.Id != workload.Id && w.ServerId == serverId && w.ImportedFrom == "coolify" && w.ImportedId != null && w.CurrentDeploymentId != null)
                .ToListAsync(ct);
            // One that runs here without its data does not stand in for the one that has it.
            var replaced = others.Where(w => w.EnvironmentId == workload.EnvironmentId && (w.DataMovedAt is not null || !HandoverPlanner.KeepsData(w.ImportedId!, containers)))
                .Select(w => w.ImportedId!).ToList();
            var network = DeploymentPlanBuilder.EnvironmentNetwork(workload.EnvironmentId);
            var attach = ToAttach(containers, values, replaced, network)
                .Select(name => (Container: name, Name: name, Text: $"{name} still runs in Coolify: connected to this environment's network, so the application reaches it under the same name."))
                .Concat(others.Where(w => w.DataMovedAt is not null && w.EnvironmentId != workload.EnvironmentId)
                    .SelectMany(w => HandoverPlanner.Own(w, containers).Where(c => c.State == ContainerRunState.Running && c.Networks.All(n => n.Network != network))
                        .Select(c => (Container: HandoverPlanner.Name(c), Name: FormerName(w, c))).Where(x => values.Any(v => Names(v, x.Name)))
                        .Select(x => (x.Container, x.Name, Text: $"{w.Name} runs in another environment here: connected to this one's network as {x.Name}, the name the application uses."))))
                .ToList();
            if (attach.Count == 0) return containers;

            await resolver.ExecuteAsync<NetworkCreateCommand, DockerNetwork>(
                serverId, new NetworkCreateCommand(network, IfNotExists: true), ServerJobSupport.Options(context, "neighbours.network"), ct);
            foreach (var (container, name, text) in attach)
            {
                var attached = await resolver.ExecuteAsync<NetworkConnectCommand, Unit>(
                    serverId, new NetworkConnectCommand(network, container, container == name ? null : [name]), ServerJobSupport.Options(context, $"neighbours.{context.Attempt}.{container}"), ct);
                await context.Log.WriteSystemAsync(attached.Outcome.Succeeded ? text
                    : $"{name} could not be connected to this environment's network: {attached.Outcome.ErrorMessage}", ct);
            }

            return containers;
        }
        catch (ServerTransportException ex)
        {
            await context.Log.WriteSystemAsync($"Could not look for what the application still uses in Coolify: {ex.Message}", ct);
            return [];
        }
    }

    /// <summary>The host name Coolify gave what <paramref name="container"/> stands for.</summary>
    private static string FormerName(Workload workload, DockerContainer container) =>
        container.Labels.GetValueOrDefault("com.docker.compose.service") is { Length: > 0 } service ? $"{service}-{workload.ImportedId}" : workload.ImportedId!;

    /// <summary>
    /// Which networks a container here has to join, and under which names, to stand where its copy in Coolify stood: applications that are still
    /// there, or in another environment, go on reaching it. <paramref name="before"/> is the server before this deployment: a network the replaced
    /// container was connected to for another environment is joined again.
    /// </summary>
    public static IReadOnlyList<(string Network, string Container, IReadOnlyList<string> Names)> Places(
        Workload workload, IReadOnlyList<DockerContainer> containers, IReadOnlyList<DockerContainer> before)
    {
        var own = DeploymentPlanBuilder.EnvironmentNetwork(workload.EnvironmentId);
        var former = HandoverPlanner.FormerOf(workload.ImportedId ?? "", containers).ToList();
        var places = new List<(string, string, IReadOnlyList<string>)>();
        foreach (var container in HandoverPlanner.Own(workload, containers).Where(c => c.State == ContainerRunState.Running))
        {
            var service = container.Labels.GetValueOrDefault("com.docker.compose.service");
            var stoodFor = former.Where(f => f.Service == service).Select(f => f.Container).ToList();
            var names = stoodFor.Select(HandoverPlanner.Name).Prepend(FormerName(workload, container)).Distinct(StringComparer.Ordinal).ToList();
            var networks = stoodFor.SelectMany(c => c.Networks).Select(n => n.Network)
                .Concat(HandoverPlanner.Own(workload, before).Where(c => c.Labels.GetValueOrDefault("com.docker.compose.service") == service)
                    .SelectMany(c => c.Networks).Select(n => n.Network).Where(n => n.StartsWith("aethera-env-", StringComparison.Ordinal)))
                .Where(n => n != own && n is not ("bridge" or "host" or "none") && container.Networks.All(has => has.Network != n)).Distinct(StringComparer.Ordinal);
            places.AddRange(networks.Select(n => (n, HandoverPlanner.Name(container), (IReadOnlyList<string>)names)));
        }

        return places;
    }

    /// <summary>After a deployment of a workload whose data is here: see <see cref="Places"/>. Best effort, a network can be gone with Coolify.</summary>
    internal static async Task TakePlaceAsync(JobContext context, Workload workload, IReadOnlyList<DockerContainer> before, CancellationToken ct)
    {
        try
        {
            var run = HandoverRun.For(context, workload);
            foreach (var (network, container, names) in Places(workload, await run.ListAsync(ct), before))
            {
                var joined = await run.TryAsync<NetworkConnectCommand, Unit>(new NetworkConnectCommand(network, container, names), "place", ct);
                await run.SayAsync(joined.Succeeded ? $"Reached as {names[0]} in the network {network} too, as before."
                    : $"Could not join the network {network}: {joined.ErrorMessage}", ct);
            }
        }
        catch (JobFailedException ex)
        {
            await context.Log.WriteSystemAsync($"Could not join the networks its copy in Coolify was in: {ex.Message}", ct);
        }
    }
}
