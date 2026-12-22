using System.Globalization;
using Aethera.Domain;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aethera.Infrastructure.Notifications.Detectors;

/// <summary>
/// Checks active agent servers' client certificates (<c>CertExpiresAt</c>): opens a warning at 7 days remaining, escalates to critical at
/// 2 days or expired, and resolves automatically once renewed past 7 days (ADR 0014).
/// </summary>
public sealed class AgentCertificateDetector(IServiceScopeFactory scopes, Notifier notifier, IClock clock) : IDetector
{
    public const string KeyPrefix = "agent-cert:";
    public static readonly TimeSpan WarnThreshold = TimeSpan.FromDays(7);
    public static readonly TimeSpan CriticalThreshold = TimeSpan.FromDays(2);

    public string Name => "agent-certificates";

    public TimeSpan Interval => TimeSpan.FromHours(6);

    public static string KeyOf(Guid serverId) => KeyPrefix + serverId;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();

        var servers = await db.Servers.AsNoTracking()
            .Where(s => s.Lifecycle == ServerLifecycle.Active && s.Transport == ServerTransport.Agent)
            .Select(s => new { s.Id, s.OrganizationId, s.Name, s.CertExpiresAt })
            .ToListAsync(cancellationToken);

        var openAlerts = await db.Alerts.AsNoTracking()
            .Where(a => a.State == AlertState.Open && a.DedupKey.StartsWith(KeyPrefix))
            .Select(a => new { a.OrganizationId, a.DedupKey })
            .ToListAsync(cancellationToken);
        var openKeys = openAlerts.Select(a => a.DedupKey).ToHashSet(StringComparer.Ordinal);

        foreach (var server in servers)
        {
            if (server.CertExpiresAt is not { } expiresAt) continue;
            var key = KeyOf(server.Id);
            var remaining = expiresAt - now;
            var details = new Dictionary<string, string>
            {
                ["resource"] = server.Name,
                ["expires"] = expiresAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
            };

            if (remaining <= WarnThreshold)
            {
                var expired = remaining <= TimeSpan.Zero;
                var severity = expired || remaining <= CriticalThreshold ? AlertSeverity.Critical : AlertSeverity.Warning;
                var days = expired ? 0 : Math.Max(0, (int)Math.Floor(remaining.TotalDays));
                await notifier.PublishAsync(new NotificationEvent(
                    server.OrganizationId,
                    NotificationEvents.CertificateExpiring,
                    severity,
                    expired
                        ? $"The agent certificate for {server.Name} has expired"
                        : $"The agent certificate for {server.Name} expires in {days} day(s)",
                    expired
                        ? "The agent can no longer renew automatically. Re-enroll the agent with a new join token."
                        : "Ensure the agent can reach the control plane to renew its client certificate before expiry.")
                {
                    ResourceType = "server",
                    ResourceId = server.Id,
                    Path = $"/servers/{server.Id}",
                    AlertKey = key,
                    Details = details,
                }, cancellationToken);
            }
            else if (openKeys.Contains(key))
            {
                await notifier.PublishAsync(new NotificationEvent(
                    server.OrganizationId,
                    NotificationEvents.CertificateExpiring,
                    AlertSeverity.Info,
                    $"The agent certificate for {server.Name} was renewed",
                    "The client certificate is valid for more than 7 days again.")
                {
                    ResourceType = "server",
                    ResourceId = server.Id,
                    Path = $"/servers/{server.Id}",
                    AlertKey = key,
                    Resolves = true,
                    Details = details,
                }, cancellationToken);
            }
        }

        // Resolve alerts left open for servers that were deleted, disabled, or moved off agent transport.
        var activeIds = servers.Select(s => s.Id).ToHashSet();
        foreach (var alert in openAlerts)
        {
            if (Guid.TryParse(alert.DedupKey[KeyPrefix.Length..], out var id) && !activeIds.Contains(id))
                await notifier.ResolveQuietlyAsync(alert.OrganizationId, alert.DedupKey, cancellationToken);
        }
    }
}
