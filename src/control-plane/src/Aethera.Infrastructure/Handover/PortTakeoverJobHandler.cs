using Aethera.Domain;
using Aethera.Domain.Transport;
using Aethera.Engine.Deployments;
using Aethera.Engine.Proxy;
using Aethera.Infrastructure.Agents.Jobs;
using Aethera.Infrastructure.Crypto;
using Aethera.Infrastructure.Deployments;
using Aethera.Infrastructure.Jobs;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Aethera.Infrastructure.Handover;

/// <summary>Payload of <c>server.proxy_takeover</c>.</summary>
public sealed class PortTakeoverPayload
{
    public Guid ServerId { get; set; }

    /// <summary>The other direction: Coolify's proxy gets 80 and 443 again and Aethera's goes to <see cref="HttpPort"/> and <see cref="HttpsPort"/>.</summary>
    public bool GiveBack { get; set; }

    public int HttpPort { get; set; } = 80;
    public int HttpsPort { get; set; } = 443;

    /// <summary>Go ahead although some sites of Coolify's proxy will stop working.</summary>
    public bool LeaveSites { get; set; }
}

/// <summary>Reads what <see cref="PortTakeoverPlanner"/> decides from.</summary>
public static class PortTakeoverReader
{
    /// <exception cref="ServerTransportException">The server cannot be reached, or could not list its containers.</exception>
    public static async Task<PortTakeoverPlan> ReadAsync(
        AetheraDbContext db, IServerTransportResolver resolver, ProxyOptions options, Guid serverId, CancellationToken ct)
    {
        var listed = await resolver.ExecuteAsync<ContainerListCommand, IReadOnlyList<DockerContainer>>(
            serverId, new ContainerListCommand(), CommandOptions.For($"takeover-list:{Guid.NewGuid():N}"), ct);
        var containers = listed.Outcome.EnsureSucceeded();
        if (containers.All(c => HandoverPlanner.Name(c) != HandoverPlanner.ProxyContainer)) return new(PortHolder.None, [], [], []);

        IReadOnlyList<ProxyCertificateInfo>? certificates = null;
        try
        {
            var read = await resolver.ExecuteAsync<ProxyCertificatesCommand, IReadOnlyList<ProxyCertificateInfo>>(
                serverId, new ProxyCertificatesCommand(), CommandOptions.For($"takeover-certificates:{Guid.NewGuid():N}"), ct);
            certificates = read.Outcome.EnsureSucceeded();
        }
        catch (ServerTransportException ex) when (ex.Code == TransportErrors.Unsupported)
        {
            // An older agent: the plan says so.
        }

        var workloads = await db.Workloads.AsNoTracking().Include(w => w.Volumes).Include(w => w.Domains)
            .Where(w => w.ServerId == serverId && w.ImportedFrom == ProxyTakeoverSpec.Coolify && w.ImportedId != null).ToListAsync(ct);
        var live = workloads.Select(w => w.CurrentDeploymentId).OfType<Guid>().ToList();
        var snapshots = await db.Deployments.AsNoTracking().Where(d => live.Contains(d.Id)).Select(d => new { d.WorkloadId, d.ConfigSnapshotJson }).ToListAsync(ct);
        var served = snapshots.ToDictionary(s => s.WorkloadId, s => (IReadOnlySet<(string, string)>)(DeploymentSnapshot.TryFromJson(s.ConfigSnapshotJson, out var snapshot)
            ? snapshot!.Domains.Select(d => (d.Hostname, string.IsNullOrEmpty(d.PathPrefix) ? "/" : d.PathPrefix)).ToHashSet() : []));
        return PortTakeoverPlanner.Build(containers, workloads, served, certificates, await ProxyConfigurator.AcmeAvailableAsync(db, options, ct));
    }
}

/// <summary>
/// <c>server.proxy_takeover</c>: exchanges ports 80 and 443 between Coolify's proxy and Aethera's (ADR 0021). The agent does it in one command, because
/// half of it must never depend on a connection to the control plane.
/// </summary>
public sealed class PortTakeoverJobHandler : IJobHandler
{
    public const string JobType = "server.proxy_takeover";

    public string Type => JobType;

    public static string LockKey(Guid serverId) => $"server:{serverId}:proxy";

    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        var sp = context.Services;
        var db = sp.GetRequiredService<AetheraDbContext>();
        var resolver = sp.GetRequiredService<IServerTransportResolver>();
        var options = sp.GetRequiredService<IOptions<ProxyOptions>>().Value;
        var payload = context.GetPayload<PortTakeoverPayload>();
        var id = payload.ServerId;
        var server = await db.Servers.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
                     ?? throw JobFailedException.Permanent("server.not_found", "The server no longer exists", failedStep: "start");

        PortTakeoverPlan plan;
        try
        {
            plan = await PortTakeoverReader.ReadAsync(db, resolver, options, id, cancellationToken);
        }
        catch (ServerTransportException ex)
        {
            throw ServerJobSupport.Translate(ex, "check");
        }

        if (plan.Holder == (payload.GiveBack ? PortHolder.Coolify : PortHolder.Aethera))
        {
            await context.Log.WriteSystemAsync($"{(payload.GiveBack ? "Coolify's proxy" : "Aethera's proxy")} already has ports 80 and 443.", cancellationToken);
            await StoreAsync(db, id, payload.HttpPort, payload.HttpsPort);
            return;
        }

        var leaving = plan.Sites.Where(s => s.Readiness != SiteReadiness.Ready).ToList();
        var blocked = plan.Blockers.Concat(payload.GiveBack || payload.LeaveSites || leaving.Count == 0 ? [] : leaving.Select(s => $"{s.Host}{(s.Path == "/" ? "" : s.Path)}: {s.Reason}")).ToList();
        if (plan.Holder == PortHolder.None) blocked = ["There is no proxy of Coolify on this server."];
        if (blocked.Count > 0) throw JobFailedException.Permanent("takeover.blocked", "The ports cannot be taken over yet", string.Join(" ", blocked), "check");

        var sites = plan.Sites.Where(s => s.Readiness == SiteReadiness.Ready).Select(s => new ProxySiteSpec(s.Host, s.Path, s.Https)).ToList();
        await context.Log.WriteSystemAsync(payload.GiveBack
            ? $"Giving ports 80 and 443 back to Coolify's proxy. Aethera's goes to {payload.HttpPort} and {payload.HttpsPort}."
            : $"Taking ports 80 and 443 over from Coolify's proxy, with its certificates. Every site is tried on the new proxy before a visitor is sent there ({sites.Count}).", cancellationToken);
        foreach (var site in payload.GiveBack ? [] : leaving) await context.Log.WriteSystemAsync($"{site.Host}{(site.Path == "/" ? "" : site.Path)} stops working: {site.Reason}", cancellationToken);

        // Stored first: a deployment that ensures the proxy meanwhile waits in the agent for the exchange, and must not undo it afterwards.
        await StoreAsync(db, id, payload.HttpPort, payload.HttpsPort);
        ProxyEnsured result;
        try
        {
            var command = await ProxyConfigurator.BuildEnsureCommandAsync(
                db, sp.GetRequiredService<ISecretProtector>(), sp.GetRequiredService<IProxyProvider>(), options, id, context.Secrets.Register, cancellationToken, (payload.HttpPort, payload.HttpsPort));
            command = command with { Takeover = new ProxyTakeoverSpec(ProxyTakeoverSpec.Coolify, payload.GiveBack, sites) };
            var outcome = (await resolver.ExecuteAsync<ProxyEnsureCommand, ProxyEnsured>(id, command, new CommandOptions
            {
                IdempotencyKey = context.IdempotencyKey("takeover"), JobId = context.JobId, OrganizationId = context.Job.OrganizationId, ActorUserId = context.Job.CreatedBy,
                Deadline = DateTimeOffset.UtcNow.AddMinutes(12),
                // The exchange is not cancelled half way: the agent finishes it or goes back.
            }, CancellationToken.None)).Outcome;
            if (!outcome.Succeeded) throw ServerJobSupport.Translate(outcome, "takeover", "takeover.failed");
            result = outcome.EnsureSucceeded();
        }
        catch (Exception ex)
        {
            await StoreAsync(db, id, server.ProxyHttpPort ?? 80, server.ProxyHttpsPort ?? 443);
            throw ex is ServerTransportException transport ? ServerJobSupport.Translate(transport, "takeover") : ex;
        }

        if (result.CertificatesImported.Count > 0)
            await context.Log.WriteSystemAsync($"Certificates taken over: {string.Join(", ", result.CertificatesImported)}. Aethera's proxy renews them from now on.", CancellationToken.None);
        await context.Log.WriteSystemAsync(payload.GiveBack
            ? "Done: Coolify's proxy has ports 80 and 443 again, and passes the visitors of the applications that moved on to Aethera."
            : "Done: Aethera has ports 80 and 443. Coolify's proxy is stopped and kept. Stop it in Coolify too (Server > Proxy), so that Coolify does not try to start it.", CancellationToken.None);
        context.SetResult(new { holder = payload.GiveBack ? "coolify" : "aethera", certificates = result.CertificatesImported, sites = sites.Count });
    }

    /// <summary>Written directly: heartbeats of the agent change the row, and its version, all the time.</summary>
    private static Task StoreAsync(AetheraDbContext db, Guid id, int http, int https)
    {
        int? storedHttp = http == 80 ? null : http, storedHttps = https == 443 ? null : https;
        return db.Servers.Where(s => s.Id == id).ExecuteUpdateAsync(
            u => u.SetProperty(s => s.ProxyHttpPort, storedHttp).SetProperty(s => s.ProxyHttpsPort, storedHttps), CancellationToken.None);
    }
}
