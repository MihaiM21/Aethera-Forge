using System.Net.Sockets;
using System.Security.Cryptography;
using Aethera.Domain;
using Aethera.Infrastructure.Notifications;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aethera.Infrastructure.SelfOps;

/// <summary>Outcome of a single dead-man's switch heartbeat attempt. Never contains the configured URL path or token.</summary>
public sealed record DeadManSwitchPingResult(bool Ok, int? StatusCode, string? Error, DateTimeOffset TestedAt);

/// <summary>
/// Periodically verifies PostgreSQL connectivity (<c>SELECT 1</c>) and sends an HTTP <c>GET</c> heartbeat to the encrypted
/// dead-man's switch URL (ADR 0014). The URL is never logged or included in error messages.
/// </summary>
public sealed class DeadManSwitchService(
    HttpClient http,
    IServiceScopeFactory scopes,
    IOptions<NotificationOptions> notificationOptions,
    IClock clock,
    IHostEnvironment environment,
    ILogger<DeadManSwitchService> logger) : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(10);

    private DateTimeOffset? _lastAttemptAt;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (AetheraHost.IsOpenApiGeneration || environment.IsEnvironment("Testing")) return;
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
            using var timer = new PeriodicTimer(PollInterval);
            do
            {
                try
                {
                    await RunDueAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("Dead-man's switch tick failed ({ErrorType})", ex.GetType().Name);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Checks whether a scheduled heartbeat is due and sends it if PostgreSQL answers <c>SELECT 1</c>.</summary>
    public async Task<DeadManSwitchPingResult?> RunDueAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
        var setting = await ResilienceStore.GetDeadManSwitchAsync(db, cancellationToken);
        if (!setting.Enabled || !setting.HasUrl) return null;

        var now = clock.UtcNow;
        var interval = TimeSpan.FromSeconds(Math.Clamp(setting.IntervalSeconds, DeadManSwitchSetting.MinIntervalSeconds, DeadManSwitchSetting.MaxIntervalSeconds));
        if (_lastAttemptAt is { } last && now - last < interval) return null;
        _lastAttemptAt = now;

        return await PingWithDbCheckAsync(scope.ServiceProvider, db, setting, cancellationToken);
    }

    /// <summary>Sends one heartbeat immediately for the <c>/test</c> endpoint (whether enabled or not, as long as a URL is saved).</summary>
    public async Task<DeadManSwitchPingResult> TestAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
        var setting = await ResilienceStore.GetDeadManSwitchAsync(db, cancellationToken);
        var now = clock.UtcNow;
        if (!setting.HasUrl)
            return new DeadManSwitchPingResult(false, null, "No dead-man's switch URL is configured.", now);

        var protector = scope.ServiceProvider.GetRequiredService<ISecretProtector>();
        string? url;
        try
        {
            url = ResilienceStore.UnprotectUrl(protector, setting);
        }
        catch (CryptographicException)
        {
            var decryptFailed = new DeadManSwitchPingResult(false, null, "The configured URL could not be decrypted with the current master key.", now);
            await ResilienceStore.SaveDeadManSwitchPingResultAsync(db, decryptFailed.TestedAt, null, decryptFailed.Error, cancellationToken);
            return decryptFailed;
        }

        if (string.IsNullOrWhiteSpace(url))
            return new DeadManSwitchPingResult(false, null, "No dead-man's switch URL is configured.", now);

        var result = await SendPingAsync(http, url, notificationOptions.Value.AllowPrivateWebhookTargets, now, cancellationToken);
        await ResilienceStore.SaveDeadManSwitchPingResultAsync(db, result.TestedAt, result.StatusCode, result.Error, cancellationToken);
        return result;
    }

    private async Task<DeadManSwitchPingResult?> PingWithDbCheckAsync(
        IServiceProvider services, AetheraDbContext db, DeadManSwitchSetting setting, CancellationToken cancellationToken)
    {
        try
        {
            _ = await db.Database.SqlQueryRaw<int>("SELECT 1 AS \"Value\"").SingleAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Dead-man's switch skipped ping because PostgreSQL check failed ({ErrorType})", ex.GetType().Name);
            return null;
        }

        var now = clock.UtcNow;
        var protector = services.GetRequiredService<ISecretProtector>();
        string? url;
        try
        {
            url = ResilienceStore.UnprotectUrl(protector, setting);
        }
        catch (CryptographicException)
        {
            var failed = new DeadManSwitchPingResult(false, null, "The configured URL could not be decrypted with the current master key.", now);
            await ResilienceStore.SaveDeadManSwitchPingResultAsync(db, failed.TestedAt, null, failed.Error, cancellationToken);
            return failed;
        }

        if (string.IsNullOrWhiteSpace(url)) return null;
        var result = await SendPingAsync(http, url, notificationOptions.Value.AllowPrivateWebhookTargets, now, cancellationToken);
        await ResilienceStore.SaveDeadManSwitchPingResultAsync(db, result.TestedAt, result.StatusCode, result.Error, cancellationToken);
        if (!result.Ok)
            logger.LogWarning("Dead-man's switch heartbeat failed (status {StatusCode}): {Error}", result.StatusCode, result.Error);
        return result;
    }

    /// <summary>Executes one policy-checked HTTP <c>GET</c> ping. Error text never echoes the request URL or token.</summary>
    public static async Task<DeadManSwitchPingResult> SendPingAsync(
        HttpClient http, string url, bool allowPrivateTargets, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (WebhookTargetPolicy.Check(url, allowPrivateTargets) is { } refusal)
            return new DeadManSwitchPingResult(false, null, refusal, now);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("Aethera-DeadManSwitch/1");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(PingTimeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            if (status is >= 200 and < 300)
                return new DeadManSwitchPingResult(true, status, null, now);
            if (status is >= 300 and < 400)
                return new DeadManSwitchPingResult(false, status, $"The endpoint answered {status} (a redirect). Redirects are not followed.", now);
            return new DeadManSwitchPingResult(false, status, $"The endpoint answered {status}.", now);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new DeadManSwitchPingResult(false, null, $"The endpoint did not answer within {PingTimeout.TotalSeconds:0.#} seconds.", now);
        }
        catch (HttpRequestException ex)
        {
            var message = ex.Message.Contains("private, loopback", StringComparison.Ordinal)
                || ex.InnerException?.Message.Contains("private, loopback", StringComparison.Ordinal) == true
                ? "The host resolves only to private, loopback or link-local addresses."
                : ex.InnerException is SocketException socket
                    ? $"Could not reach the endpoint ({socket.SocketErrorCode})."
                    : "Could not reach the endpoint.";
            return new DeadManSwitchPingResult(false, null, message, now);
        }
    }
}
