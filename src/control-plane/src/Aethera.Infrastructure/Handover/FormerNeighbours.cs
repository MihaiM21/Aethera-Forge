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

    /// <summary>Called by a deployment before the container starts. Best effort: an application that does not need it must still deploy.</summary>
    internal static async Task AttachAsync(
        JobContext context, AetheraDbContext db, IServerTransportResolver resolver, Workload workload, Guid serverId, IReadOnlyCollection<string> values, CancellationToken ct)
    {
        if (workload is not Application || workload.ImportedFrom != "coolify" || values.Count == 0) return;
        try
        {
            var listed = await resolver.ExecuteAsync<ContainerListCommand, IReadOnlyList<DockerContainer>>(
                serverId, new ContainerListCommand(LabelFilters: ["coolify.managed=true"]), ServerJobSupport.Options(context, "neighbours.list"), ct);
            if (!listed.Outcome.Succeeded) return;
            var replaced = await db.Workloads.AsNoTracking()
                .Where(w => w.EnvironmentId == workload.EnvironmentId && w.ServerId == serverId && w.ImportedId != null && w.CurrentDeploymentId != null)
                .Select(w => w.ImportedId!).ToListAsync(ct);
            var network = DeploymentPlanBuilder.EnvironmentNetwork(workload.EnvironmentId);
            var names = ToAttach(listed.Outcome.EnsureSucceeded(), values, replaced, network);
            if (names.Count == 0) return;

            await resolver.ExecuteAsync<NetworkCreateCommand, DockerNetwork>(
                serverId, new NetworkCreateCommand(network, IfNotExists: true), ServerJobSupport.Options(context, "neighbours.network"), ct);
            foreach (var name in names)
            {
                var attached = await resolver.ExecuteAsync<NetworkConnectCommand, Unit>(
                    serverId, new NetworkConnectCommand(network, name), ServerJobSupport.Options(context, $"neighbours.{name}"), ct);
                await context.Log.WriteSystemAsync(attached.Outcome.Succeeded
                    ? $"{name} still runs in Coolify: connected to this environment's network, so the application reaches it under the same name."
                    : $"{name} still runs in Coolify and could not be connected to this environment's network: {attached.Outcome.ErrorMessage}", ct);
            }
        }
        catch (ServerTransportException ex)
        {
            await context.Log.WriteSystemAsync($"Could not look for what the application still uses in Coolify: {ex.Message}", ct);
        }
    }
}
