using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using Aethera.Domain;
using Aethera.Infrastructure.Crypto;
using Aethera.Infrastructure.Jobs;
using Aethera.Infrastructure.Persistence;
using Aethera.Infrastructure.SelfOps;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aethera.Infrastructure.Backups;

/// <summary>Result of listing a PostgreSQL custom-format dump with <c>pg_restore --list</c>.</summary>
public sealed record PgRestoreListResult(bool Checked, int? Entries, string? Error);

/// <summary>Seam over <c>pg_restore --list</c> so restore verification drills are testable without host PostgreSQL tools.</summary>
public interface IPgRestoreLister
{
    bool IsAvailable();

    Task<PgRestoreListResult> ListAsync(string dumpPath, CancellationToken cancellationToken);
}

public sealed class PgRestoreLister(string pgRestore = "pg_restore") : IPgRestoreLister
{
    public bool IsAvailable()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(pgRestore, "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (process is null) return false;
            if (!process.WaitForExit(5000))
            {
                process.Kill();
                return false;
            }

            return process.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false;
        }
    }

    public async Task<PgRestoreListResult> ListAsync(string dumpPath, CancellationToken cancellationToken)
    {
        if (!IsAvailable())
            return new PgRestoreListResult(Checked: false, Entries: null, Error: null);

        var start = new ProcessStartInfo(pgRestore)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("--list");
        start.ArgumentList.Add(dumpPath);

        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (Win32Exception)
        {
            return new PgRestoreListResult(Checked: false, Entries: null, Error: null);
        }

        if (process is null)
            return new PgRestoreListResult(Checked: false, Entries: null, Error: null);

        using (process)
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw;
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (process.ExitCode != 0)
            {
                var detail = stderr.Trim();
                return new PgRestoreListResult(Checked: true, Entries: null,
                    Error: detail.Length > 0 ? $"pg_restore --list failed: {Truncate(detail)}" : $"pg_restore --list exited with code {process.ExitCode}.");
            }

            return new PgRestoreListResult(Checked: true, Entries: CountTocEntries(stdout), Error: null);
        }
    }

    /// <summary>Counts non-comment, non-empty table-of-contents lines emitted by <c>pg_restore --list</c>.</summary>
    public static int CountTocEntries(string tocOutput)
    {
        var count = 0;
        foreach (var raw in tocOutput.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length > 0 && !line.StartsWith(';')) count++;
        }

        return count;
    }

    private static string Truncate(string text) => text.Length > 400 ? text[..400] : text;
}

/// <summary>
/// Downloads the newest succeeded off-site control-plane backup, checks its SHA-256, decrypts the full AEB1 stream via <see cref="MasterKeyring"/>,
/// and optionally lists its archive entries with <c>pg_restore --list</c> without touching the live database (ADR 0014).
/// </summary>
public sealed class ControlPlaneBackupVerifier(
    AetheraDbContext db,
    MasterKeyring keyring,
    IBackupObjectStore store,
    BackupSecretReader secrets,
    IPgRestoreLister pgRestore,
    INotifier notifier,
    IClock clock,
    ILogger<ControlPlaneBackupVerifier> logger)
{
    public const string AlertKey = "backup-verify:controlplane";

    public static Task<BackupRun?> FindLatestVerifiableRunAsync(AetheraDbContext db, Guid? organizationId, Guid? runId, CancellationToken cancellationToken)
    {
        var query = db.BackupRuns
            .Include(r => r.Policy)
            .ThenInclude(p => p.Destination)
            .Where(r => r.Kind == BackupKind.ControlPlane
                        && r.Status == BackupRunStatus.Succeeded
                        && r.PrunedAt == null
                        && r.ObjectKey != null
                        && r.Policy.Destination.Kind == BackupDestinationKind.S3);

        if (organizationId is { } org) query = query.Where(r => r.OrganizationId == org);
        if (runId is { } id) query = query.Where(r => r.Id == id);
        return query.OrderByDescending(r => r.FinishedAt ?? r.CreatedAt).ThenByDescending(r => r.Id).FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<LastVerifySetting> VerifyAsync(Guid organizationId, Guid? runId, ISecretRedactor? redactor, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var run = await FindLatestVerifiableRunAsync(db, organizationId, runId, cancellationToken);
        if (run is null)
        {
            var missing = new LastVerifySetting(now, "failed", runId, null, null, null, PgRestoreChecked: false,
                "No succeeded off-site control-plane backup exists to verify.");
            await ResilienceStore.SaveLastVerifyAsync(db, missing, now, cancellationToken);
            await NotifyAsync(organizationId, missing);
            return missing;
        }

        var directory = Path.Combine(Path.GetTempPath(), "aethera-verify-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var encryptedPath = Path.Combine(directory, "backup.pgdump.aeb");
        var dumpPath = Path.Combine(directory, "backup.pgdump");

        long? rawSize = null;
        int? entries = null;
        var pgRestoreChecked = false;
        string? error = null;
        try
        {
            var destination = run.Policy.Destination;
            var secret = destination.SecretAccessKeySecretId is { } secretId
                ? await secrets.ReadAsync(secretId, redactor, cancellationToken)
                : "";
            var target = BackupLocations.S3(destination, secret);

            await store.DownloadFileAsync(target, run.ObjectKey!, encryptedPath, cancellationToken);

            if (!string.IsNullOrWhiteSpace(run.StoredSha256))
            {
                await using var hashStream = File.OpenRead(encryptedPath);
                var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(hashStream, cancellationToken));
                if (!string.Equals(digest, run.StoredSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new BackupFailure("backup.sha256_mismatch", "Downloaded object SHA-256 does not match the recorded hash.");
            }

            var dumpOpts = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) dumpOpts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var input = File.OpenRead(encryptedPath))
            await using (var output = new FileStream(dumpPath, dumpOpts))
            {
                rawSize = await Aeb1Decryptor.DecryptAsync(input, output,
                    keyId => BackupKeys.TryForKeyId(keyring, keyId, out var key) ? key!.Key : null, cancellationToken);
            }

            var list = await pgRestore.ListAsync(dumpPath, cancellationToken);
            pgRestoreChecked = list.Checked;
            entries = list.Entries;
            if (list.Error is not null)
                throw new BackupFailure("backup.archive_invalid", list.Error);
        }
        catch (Exception ex) when (ex is BackupFailure or Aeb1Exception or IOException or UnauthorizedAccessException
                                       or Amazon.Runtime.AmazonServiceException or Amazon.Runtime.AmazonClientException or HttpRequestException)
        {
            error = ex switch
            {
                Amazon.Runtime.AmazonServiceException or Amazon.Runtime.AmazonClientException or HttpRequestException
                    => "Could not download backup: " + S3BackupObjectStore.Describe(ex),
                _ => ex.Message,
            };
            if (redactor is not null) error = redactor.Redact(error);
            if (error.Length > 500) error = error[..500];
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        var result = new LastVerifySetting(
            now,
            error is null ? "succeeded" : "failed",
            run.Id,
            run.ObjectKey,
            rawSize,
            entries,
            pgRestoreChecked,
            error);
        await ResilienceStore.SaveLastVerifyAsync(db, result, now, cancellationToken);
        await NotifyAsync(run.OrganizationId, result);
        return result;
    }

    private async Task NotifyAsync(Guid organizationId, LastVerifySetting result)
    {
        try
        {
            var succeeded = result.Status == "succeeded";
            var details = new Dictionary<string, string>();
            if (result.RunId is { } id) details["runId"] = id.ToString();
            if (result.ObjectKey is not null) details["objectKey"] = result.ObjectKey;
            if (result.ArchiveEntries is { } count) details["archiveEntries"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
            details["pgRestoreChecked"] = result.PgRestoreChecked ? "true" : "false";

            var message = succeeded
                ? result.PgRestoreChecked
                    ? $"Verified SHA-256, AEB1 decryption ({result.RawSizeBytes} bytes) and pg_restore archive ({result.ArchiveEntries} entries)."
                    : $"Verified SHA-256 and AEB1 decryption ({result.RawSizeBytes} bytes); pg_restore was not available so archive listing was skipped."
                : result.Error;

            await notifier.PublishAsync(new NotificationEvent(
                organizationId,
                succeeded ? NotificationEvents.BackupSucceeded : NotificationEvents.BackupFailed,
                succeeded ? AlertSeverity.Info : AlertSeverity.Critical,
                succeeded ? "Control-plane backup verification succeeded" : "Control-plane backup verification failed",
                message)
            {
                ResourceType = "system",
                Path = "/settings#backups",
                AlertKey = AlertKey,
                Resolves = succeeded,
                Details = details,
            }, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not publish notification for backup verification drill");
        }
    }
}

/// <summary><c>backup.verify</c>: runs the control-plane restore verification drill.</summary>
public sealed class BackupVerifyJobHandler : IJobHandler
{
    public string Type => BackupJobs.VerifyType;

    public async Task ExecuteAsync(JobContext context, CancellationToken cancellationToken)
    {
        var payload = context.GetPayload<BackupVerifyPayload>();
        var verifier = context.Services.GetRequiredService<ControlPlaneBackupVerifier>();
        await context.Log.WriteSystemAsync("Starting control-plane backup verification drill.", cancellationToken);
        var result = await verifier.VerifyAsync(context.Job.OrganizationId, payload.RunId, context.Secrets, cancellationToken);
        if (result.Status != "succeeded")
        {
            await context.Log.WriteSystemAsync($"Verification failed: {result.Error}", CancellationToken.None);
            throw JobFailedException.Permanent("backup.verify_failed", "Control-plane backup verification failed", result.Error, "verify");
        }

        var note = result.PgRestoreChecked
            ? $"pg_restore listed {result.ArchiveEntries} entries."
            : "pg_restore unavailable; archive listing skipped.";
        await context.Log.WriteSystemAsync($"Verified {result.ObjectKey} ({result.RawSizeBytes} bytes decrypted). {note}", cancellationToken);
        context.SetResult(result);
    }
}

/// <summary>Periodically schedules a monthly <c>backup.verify</c> drill when an off-site control-plane backup exists (ADR 0014).</summary>
public sealed class BackupVerifyScheduler(
    IServiceScopeFactory scopes, IClock clock, IOptions<BackupOptions> options, IHostEnvironment environment, ILogger<BackupVerifyScheduler> logger) : BackgroundService
{
    public static readonly TimeSpan VerifyInterval = TimeSpan.FromDays(30);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (AetheraHost.IsOpenApiGeneration || !(settings.SchedulerEnabled ?? !environment.IsEnvironment("Testing"))) return;
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
            using var timer = new PeriodicTimer(CheckInterval);
            do
            {
                try
                {
                    await RunOnceAsync(clock.UtcNow, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Monthly backup verification check failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async Task<bool> RunOnceAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
        var last = await ResilienceStore.GetLastVerifyAsync(db, cancellationToken);
        if (last is not null && now - last.At < VerifyInterval) return false;

        var run = await ControlPlaneBackupVerifier.FindLatestVerifiableRunAsync(db, organizationId: null, runId: null, cancellationToken);
        if (run is null) return false;

        var inFlight = await db.Jobs.AsNoTracking().AnyAsync(
            j => j.Type == BackupJobs.VerifyType
                 && j.OrganizationId == run.OrganizationId
                 && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running),
            cancellationToken);
        if (inFlight) return false;

        var queue = scope.ServiceProvider.GetRequiredService<IJobQueue>();
        await queue.EnqueueAsync(new JobRequest(BackupJobs.VerifyType, new BackupVerifyPayload { RunId = run.Id })
        {
            OrganizationId = run.OrganizationId,
            Resource = new JobResource("system", run.OrganizationId),
            LockKey = $"backup-verify:{run.OrganizationId}",
            MaxAttempts = 1,
            IdempotencyKey = $"backup-verify:{now.UtcDateTime:yyyyMM}",
        }, cancellationToken);
        scope.ServiceProvider.GetRequiredService<WorkerWakeSignal>().Pulse();
        return true;
    }
}
