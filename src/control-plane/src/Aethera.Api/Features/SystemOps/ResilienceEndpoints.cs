using System.Globalization;
using Aethera.Api.Features.Resources;
using Aethera.Api.Http;
using Aethera.Api.Http.Errors;
using Aethera.Api.Security;
using Aethera.Domain;
using Aethera.Infrastructure.Agents;
using Aethera.Infrastructure.Agents.Pki;
using Aethera.Infrastructure.Backups;
using Aethera.Infrastructure.Crypto;
using Aethera.Infrastructure.Jobs;
using Aethera.Infrastructure.Notifications;
using Aethera.Infrastructure.Persistence;
using Aethera.Infrastructure.SelfOps;
using FluentValidation;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Aethera.Api.Features.SystemOps;

public sealed record ExportRecoveryKitRequest
{
    public string? Passphrase { get; init; }
    public bool IncludeS3Credentials { get; init; }
}

public sealed class ExportRecoveryKitValidator : AbstractValidator<ExportRecoveryKitRequest>
{
    public ExportRecoveryKitValidator()
    {
        RuleFor(x => x.Passphrase).NotEmpty().MinimumLength(12).MaximumLength(1024);
    }
}

public sealed record DeadManSwitchDto(
    bool Enabled,
    int IntervalSeconds,
    bool HasUrl,
    string? TargetHost,
    DateTimeOffset? LastPingAt,
    bool? LastPingOk,
    string? LastPingError);

public sealed record UpdateDeadManSwitchRequest
{
    public bool Enabled { get; init; }
    public int? IntervalSeconds { get; init; }
    public string? Url { get; init; }
    public bool ClearUrl { get; init; }
}

public sealed class UpdateDeadManSwitchValidator : AbstractValidator<UpdateDeadManSwitchRequest>
{
    public UpdateDeadManSwitchValidator()
    {
        RuleFor(x => x.IntervalSeconds)
            .InclusiveBetween(DeadManSwitchSetting.MinIntervalSeconds, DeadManSwitchSetting.MaxIntervalSeconds)
            .When(x => x.IntervalSeconds is not null);
        RuleFor(x => x.Url).MaximumLength(2048).When(x => x.Url is not null);
    }
}

public sealed record DeadManSwitchTestDto(bool Ok, int? StatusCode, string? Error, DateTimeOffset TestedAt);

public sealed record MasterKeyConfirmationDto(DateTimeOffset ConfirmedAt, int MasterKeyVersion, Guid? ConfirmedByUserId);

public sealed record UpdateChannelDto(string Channel, string? LatestVersion, bool UpdateAvailable, DateTimeOffset? CheckedAt, string? CheckError);

public sealed record SetUpdateChannelRequest
{
    public string? Channel { get; init; }
}

public sealed class SetUpdateChannelValidator : AbstractValidator<SetUpdateChannelRequest>
{
    public SetUpdateChannelValidator()
    {
        RuleFor(x => x.Channel)
            .NotEmpty()
            .Must(c => c is ReleaseChecker.StableChannel or ReleaseChecker.PrereleaseChannel)
            .WithErrorCode("invalid_enum")
            .WithMessage($"Must be '{ReleaseChecker.StableChannel}' or '{ReleaseChecker.PrereleaseChannel}'.");
    }
}

public sealed record DoctorCheckDto(string Id, string Name, string Status, string Message);

public sealed record DoctorResponseDto(DateTimeOffset CheckedAt, string Status, IReadOnlyList<DoctorCheckDto> Checks);

public sealed record LastVerifyDto(
    DateTimeOffset At,
    string Status,
    Guid? RunId,
    string? ObjectKey,
    long? RawSizeBytes,
    int? ArchiveEntries,
    bool PgRestoreChecked,
    string? Error);

public sealed record ExpiringAgentDto(Guid ServerId, string Name, DateTimeOffset ExpiresAt, int DaysRemaining, bool Expired);

public sealed record ResilienceOverviewDto(
    int MasterKeyVersion,
    int MasterKeyCount,
    DateTimeOffset? MasterKeyConfirmedAt,
    int? MasterKeyConfirmedVersion,
    bool HasOffSiteBackupPolicy,
    bool OffSiteBackupEnabled,
    DateTimeOffset? LastOffSiteBackupAt,
    string? LastOffSiteBackupStatus,
    LastVerifyDto? LastVerify,
    DeadManSwitchDto DeadManSwitch,
    IReadOnlyList<ExpiringAgentDto> ExpiringAgents,
    bool MasterHasWorkloadRoles,
    int ActiveServerCount,
    Guid? LocalServerId,
    IReadOnlyList<ServerRole> LocalServerRoles,
    int ReadyCount,
    int TotalChecks);

/// <summary>Resilience, disaster recovery, dead-man's switch, release channel and diagnostics endpoints (ADR 0014).</summary>
internal static class ResilienceEndpoints
{
    private const int BackupMaxAgeHours = 48;
    private const int RestoreDrillMaxAgeDays = 45;
    private const int AgentCertWarnDays = 7;
    private const int AgentCertCriticalDays = 2;

    public static void Map(IEndpointRouteBuilder api)
    {
        var system = api.MapGroup("/system").WithTags("System");

        system.MapPost("/recovery-kit", ExportRecoveryKit).WithName("exportRecoveryKit")
            .WithSummary("Export an encrypted ARK1 recovery kit containing the master keyring and bootstrap parameters")
            .Validate<ExportRecoveryKitRequest>()
            .RequireAdmin(Scopes.Admin)
            .Produces(StatusCodes.Status200OK, contentType: "application/octet-stream")
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        system.MapGet("/dead-man-switch", GetDeadManSwitch).WithName("getDeadManSwitch")
            .WithSummary("Read dead-man's switch configuration and last heartbeat status (the secret URL is never returned)")
            .RequireAdmin(Scopes.Read)
            .Produces<DeadManSwitchDto>();
        system.MapPut("/dead-man-switch", UpdateDeadManSwitch).WithName("updateDeadManSwitch")
            .WithSummary("Configure the outbound dead-man's switch heartbeat URL and interval")
            .Validate<UpdateDeadManSwitchRequest>()
            .RequireAdmin(Scopes.Admin)
            .Produces<DeadManSwitchDto>();
        system.MapPost("/dead-man-switch/test", TestDeadManSwitch).WithName("testDeadManSwitch")
            .WithSummary("Send one dead-man's switch heartbeat now")
            .RequireAdmin(Scopes.Admin)
            .Produces<DeadManSwitchTestDto>();

        system.MapPost("/master-key/confirm", ConfirmMasterKey).WithName("confirmMasterKey")
            .WithSummary("Record that an administrator verified an off-host copy of the current master key version")
            .RequireAdmin(Scopes.Admin)
            .Produces<MasterKeyConfirmationDto>();

        system.MapGet("/update-channel", GetUpdateChannel).WithName("getUpdateChannel")
            .WithSummary("Get the active release update channel (stable or prerelease)")
            .RequireAdmin(Scopes.Read)
            .Produces<UpdateChannelDto>();
        system.MapPut("/update-channel", SetUpdateChannel).WithName("setUpdateChannel")
            .WithSummary("Switch the release update channel (stable or prerelease) and check immediately")
            .Validate<SetUpdateChannelRequest>()
            .RequireAdmin(Scopes.Admin)
            .Produces<UpdateChannelDto>();

        system.MapGet("/doctor", RunDoctor).WithName("getSystemDoctor")
            .WithSummary("Run host and control-plane resilience diagnostics")
            .RequireAdmin(Scopes.Read)
            .Produces<DoctorResponseDto>();

        system.MapGet("/resilience", GetResilienceOverview).WithName("getSystemResilience")
            .WithSummary("Summary of backups, recovery verification, master key confirmation, dead-man's switch, expiring agents and master role status")
            .RequireAdmin(Scopes.Read)
            .Produces<ResilienceOverviewDto>();
    }

    // ---- recovery kit -------------------------------------------------------------------------------------------------------------

    private static async Task<IResult> ExportRecoveryKit(
        ExportRecoveryKitRequest request,
        HttpContext http,
        AetheraDbContext db,
        MasterKeyring keyring,
        IInternalCa ca,
        IOptions<AgentGatewayOptions> agentOptions,
        BackupSecretReader secrets,
        ICurrentActor actor,
        IAuditLog audit,
        IClock clock,
        CancellationToken ct)
    {
        var org = actor.Org();
        var now = clock.UtcNow;

        RecoveryKitBackupDestination? destinationManifest = null;
        var cpPolicy = await db.BackupPolicies.AsNoTracking()
            .Include(p => p.Destination)
            .FirstOrDefaultAsync(p => p.OrganizationId == org && p.Kind == BackupKind.ControlPlane, ct);
        var destination = cpPolicy?.Destination is { Kind: BackupDestinationKind.S3 } cpDest
            ? cpDest
            : await db.BackupDestinations.AsNoTracking()
                .Where(d => d.OrganizationId == org && d.Kind == BackupDestinationKind.S3)
                .OrderByDescending(d => d.IsDefault)
                .ThenBy(d => d.CreatedAt)
                .FirstOrDefaultAsync(ct);

        if (destination is not null)
        {
            string? accessKeyId = null;
            string? secretAccessKey = null;
            if (request.IncludeS3Credentials)
            {
                accessKeyId = destination.AccessKeyId;
                if (destination.SecretAccessKeySecretId is { } secretId)
                {
                    try
                    {
                        secretAccessKey = await secrets.ReadAsync(secretId, redactor: null, ct);
                    }
                    catch (BackupFailure ex)
                    {
                        throw new ApiProblemException(new ApiProblem(StatusCodes.Status422UnprocessableEntity, ex.Code, ex.Message));
                    }
                }
            }

            destinationManifest = new RecoveryKitBackupDestination(
                destination.Endpoint ?? "",
                destination.Region,
                destination.Bucket ?? "",
                destination.PathPrefix,
                destination.ForcePathStyle,
                accessKeyId,
                secretAccessKey);
        }

        var caInfo = await ca.GetPublicInfoAsync(ct);
        var allEndpoints = agentOptions.Value.AllEndpoints;
        var manifest = new RecoveryKitManifest(
            RecoveryKit.FormatString,
            now,
            AppVersion.Current,
            allEndpoints[0],
            allEndpoints.Skip(1).ToList(),
            caInfo.FingerprintSha256,
            keyring.CurrentVersion,
            RecoveryKit.ExportMasterKeys(keyring),
            destinationManifest);

        var bytes = await RecoveryKit.EncryptManifestAsync(manifest, request.Passphrase!, cancellationToken: ct);

        await audit.RecordAsync(
            "system.recovery_kit_exported",
            "system",
            null,
            new { includeS3Credentials = request.IncludeS3Credentials, masterKeyVersion = keyring.CurrentVersion, keyCount = keyring.Versions.Count },
            ct);

        http.Response.Headers.CacheControl = "no-store";
        var filename = $"aethera-recovery-kit-{now.UtcDateTime:yyyyMMdd}.ark";
        return Results.File(bytes, "application/octet-stream", filename);
    }

    // ---- dead-man's switch --------------------------------------------------------------------------------------------------------

    private static async Task<Ok<DeadManSwitchDto>> GetDeadManSwitch(AetheraDbContext db, CancellationToken ct) =>
        TypedResults.Ok(ToDto(await ResilienceStore.GetDeadManSwitchAsync(db, ct)));

    private static async Task<Ok<DeadManSwitchDto>> UpdateDeadManSwitch(
        UpdateDeadManSwitchRequest request,
        AetheraDbContext db,
        ISecretProtector protector,
        IOptions<NotificationOptions> notificationOptions,
        ICurrentActor actor,
        IAuditLog audit,
        IClock clock,
        CancellationToken ct)
    {
        var current = await ResilienceStore.GetDeadManSwitchAsync(db, ct);
        var errors = new List<FieldError>();
        var hasNewUrl = !string.IsNullOrWhiteSpace(request.Url);
        if (request.ClearUrl && hasNewUrl)
            errors.Add(FieldError.AtPointer("/clearUrl", "conflict", "Do not set both url and clearUrl."));

        if (hasNewUrl && WebhookTargetPolicy.Check(request.Url, notificationOptions.Value.AllowPrivateWebhookTargets) is { } refusal)
            errors.Add(FieldError.AtPointer("/url", "invalid_url", refusal));

        var willHaveUrl = hasNewUrl || (!request.ClearUrl && current.HasUrl);
        if (request.Enabled && !willHaveUrl)
            errors.Add(FieldError.AtPointer("/url", "required", "Configure a heartbeat URL before enabling the dead-man's switch."));

        if (errors.Count > 0) throw new ApiProblemException(ApiProblems.Validation(errors));

        var interval = request.IntervalSeconds ?? (current.IntervalSeconds is >= DeadManSwitchSetting.MinIntervalSeconds and <= DeadManSwitchSetting.MaxIntervalSeconds
            ? current.IntervalSeconds
            : DeadManSwitchSetting.DefaultIntervalSeconds);

        var updated = current with { Enabled = request.Enabled, IntervalSeconds = interval };
        if (request.ClearUrl)
            updated = ResilienceStore.WithoutUrl(updated);
        else if (hasNewUrl)
            updated = ResilienceStore.WithProtectedUrl(updated, protector, request.Url!) with { LastPingAt = null, LastPingStatus = null, LastPingError = null };

        var now = clock.UtcNow;
        await ResilienceStore.SaveDeadManSwitchAsync(db, updated, actor.UserId, now, ct);
        await audit.RecordAsync(
            "system.dead_man_switch_updated",
            "system",
            null,
            new
            {
                enabled = updated.Enabled,
                intervalSeconds = updated.IntervalSeconds,
                hasUrl = updated.HasUrl,
                targetHost = updated.UrlHost,
                urlChanged = hasNewUrl,
                clearedUrl = request.ClearUrl,
            },
            ct);
        return TypedResults.Ok(ToDto(updated));
    }

    private static async Task<Ok<DeadManSwitchTestDto>> TestDeadManSwitch(DeadManSwitchService service, CancellationToken ct)
    {
        var result = await service.TestAsync(ct);
        return TypedResults.Ok(new DeadManSwitchTestDto(result.Ok, result.StatusCode, result.Error, result.TestedAt));
    }

    // ---- master key confirmation --------------------------------------------------------------------------------------------------

    private static async Task<Ok<MasterKeyConfirmationDto>> ConfirmMasterKey(
        AetheraDbContext db, MasterKeyring keyring, ICurrentActor actor, IAuditLog audit, IClock clock, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var confirmation = new MasterKeyConfirmationSetting(now, keyring.CurrentVersion, actor.UserId);
        await ResilienceStore.SaveMasterKeyConfirmationAsync(db, confirmation, actor.UserId, now, ct);
        await audit.RecordAsync("system.master_key_confirmed", "system", null, new { masterKeyVersion = keyring.CurrentVersion }, ct);
        return TypedResults.Ok(new MasterKeyConfirmationDto(confirmation.ConfirmedAt, confirmation.MasterKeyVersion, confirmation.ConfirmedByUserId));
    }

    // ---- update channel -----------------------------------------------------------------------------------------------------------

    private static async Task<Ok<UpdateChannelDto>> GetUpdateChannel(AetheraDbContext db, ReleaseChecker checker, CancellationToken ct)
    {
        var stored = await ResilienceStore.GetUpdateChannelAsync(db, ct);
        if (stored is not null && stored != checker.Channel) checker.SetChannel(stored);
        return TypedResults.Ok(ToChannelDto(checker));
    }

    private static async Task<Ok<UpdateChannelDto>> SetUpdateChannel(
        SetUpdateChannelRequest request, AetheraDbContext db, ReleaseChecker checker, ICurrentActor actor, IAuditLog audit, IClock clock, CancellationToken ct)
    {
        var channel = request.Channel!;
        await ResilienceStore.SaveUpdateChannelAsync(db, channel, actor.UserId, clock.UtcNow, ct);
        checker.SetChannel(channel);
        await audit.RecordAsync("system.update_channel_changed", "system", null, new { channel }, ct);
        await checker.CheckAsync(ct);
        return TypedResults.Ok(ToChannelDto(checker));
    }

    private static UpdateChannelDto ToChannelDto(ReleaseChecker checker) =>
        new(checker.Channel, checker.Latest?.Version, checker.UpdateAvailable, checker.CheckedAt, checker.LastError);

    // ---- doctor -------------------------------------------------------------------------------------------------------------------

    private static async Task<Ok<DoctorResponseDto>> RunDoctor(
        AetheraDbContext db,
        ILiveBus liveBus,
        IConfiguration configuration,
        IInternalCa ca,
        MasterKeyring keyring,
        IPgRestoreLister pgRestore,
        UpdaterControl updater,
        MaintenanceService maintenance,
        ICurrentActor actor,
        IClock clock,
        CancellationToken ct)
    {
        var now = clock.UtcNow;
        var org = actor.Org();
        var checks = new List<DoctorCheckDto>();

        // 1. PostgreSQL
        try
        {
            _ = await db.Database.SqlQueryRaw<int>("SELECT 1 AS \"Value\"").SingleAsync(ct);
            checks.Add(new DoctorCheckDto("postgres", "PostgreSQL", "ok", "Database connection is healthy."));
        }
        catch (Exception ex)
        {
            checks.Add(new DoctorCheckDto("postgres", "PostgreSQL", "fail", $"Database check failed ({ex.GetType().Name})."));
        }

        // 2. Redis
        var redisConfigured = !string.IsNullOrWhiteSpace(configuration.GetConnectionString(JobsServiceCollectionExtensions.RedisConnectionStringName));
        if (!redisConfigured)
        {
            checks.Add(new DoctorCheckDto("redis", "Redis", "ok", "Not configured; using in-process event bus."));
        }
        else if (liveBus is RedisLiveBus redis)
        {
            try
            {
                using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pingCts.CancelAfter(TimeSpan.FromSeconds(3));
                var ok = await redis.PingAsync(pingCts.Token);
                checks.Add(new DoctorCheckDto("redis", "Redis", ok ? "ok" : "fail", ok ? "Redis responded to PING." : "Redis did not respond to PING."));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                checks.Add(new DoctorCheckDto("redis", "Redis", "fail", $"Redis check failed ({ex.GetType().Name})."));
            }
        }
        else
        {
            checks.Add(new DoctorCheckDto("redis", "Redis", "warn", "Redis connection string is configured but the active bus is not Redis."));
        }

        // 3. Internal CA
        try
        {
            var info = await ca.GetPublicInfoAsync(ct);
            var remaining = info.NotAfter - now;
            if (remaining <= TimeSpan.Zero)
                checks.Add(new DoctorCheckDto("internal_ca", "Internal CA", "fail", "The internal CA certificate has expired."));
            else if (remaining <= TimeSpan.FromDays(30))
                checks.Add(new DoctorCheckDto("internal_ca", "Internal CA", "warn", $"The internal CA expires in {(int)Math.Floor(remaining.TotalDays)} day(s)."));
            else
                checks.Add(new DoctorCheckDto("internal_ca", "Internal CA", "ok", $"Loaded (expires {info.NotAfter.UtcDateTime:yyyy-MM-dd})."));
        }
        catch (Exception ex)
        {
            checks.Add(new DoctorCheckDto("internal_ca", "Internal CA", "fail", $"Internal CA could not be loaded ({ex.GetType().Name})."));
        }

        // 4. pg_dump / pg_restore
        var pgDumpOk = maintenance.CreateBackup()?.IsAvailable() ?? false;
        var pgRestoreOk = pgRestore.IsAvailable();
        checks.Add(new DoctorCheckDto(
            "pg_tools",
            "PostgreSQL backup tools",
            pgDumpOk && pgRestoreOk ? "ok" : "warn",
            pgDumpOk && pgRestoreOk
                ? "pg_dump and pg_restore are available."
                : $"Missing: {string.Join(", ", new[] { pgDumpOk ? null : "pg_dump", pgRestoreOk ? null : "pg_restore" }.Where(x => x is not null))}."));

        // 5. Updater container
        checks.Add(updater.IsAvailable()
            ? new DoctorCheckDto("updater", "Updater container", "ok", "Updater heartbeat is fresh.")
            : new DoctorCheckDto("updater", "Updater container", "warn", "No updater heartbeat detected; updates require `aethera update` on the host."));

        // 6. Local backup age (< 48h)
        var maintenanceState = await maintenance.GetStateAsync(ct);
        if (maintenanceState.LastBackupAt is { } lastLocal)
        {
            var age = now - lastLocal;
            checks.Add(age <= TimeSpan.FromHours(BackupMaxAgeHours)
                ? new DoctorCheckDto("local_backup", "Local database backup", "ok", $"Last local backup was {FormatAge(age)} ago.")
                : new DoctorCheckDto("local_backup", "Local database backup", "warn", $"Last local backup is {FormatAge(age)} old (threshold: {BackupMaxAgeHours}h)."));
        }
        else
        {
            checks.Add(new DoctorCheckDto("local_backup", "Local database backup", "warn", "No local database backup has been recorded yet."));
        }

        // 7. Off-site control-plane backup policy & age (< 48h)
        var offSite = await LoadOffSiteSummaryAsync(db, org, ct);
        if (!offSite.HasPolicy)
            checks.Add(new DoctorCheckDto("offsite_backup", "Off-site control-plane backup", "warn", "No off-site control-plane backup policy is configured."));
        else if (!offSite.Enabled)
            checks.Add(new DoctorCheckDto("offsite_backup", "Off-site control-plane backup", "warn", "The off-site control-plane backup policy is disabled."));
        else if (offSite.LastSucceededAt is not { } lastOffSite)
            checks.Add(new DoctorCheckDto("offsite_backup", "Off-site control-plane backup", "warn", "No succeeded off-site control-plane backup exists yet."));
        else if (now - lastOffSite > TimeSpan.FromHours(BackupMaxAgeHours))
            checks.Add(new DoctorCheckDto("offsite_backup", "Off-site control-plane backup", "warn", $"Last succeeded off-site backup is {FormatAge(now - lastOffSite)} old (threshold: {BackupMaxAgeHours}h)."));
        else
            checks.Add(new DoctorCheckDto("offsite_backup", "Off-site control-plane backup", "ok", $"Last succeeded off-site backup was {FormatAge(now - lastOffSite)} ago."));

        // 8. Master key confirmation
        var confirmation = await ResilienceStore.GetMasterKeyConfirmationAsync(db, ct);
        checks.Add(confirmation is not null && confirmation.MasterKeyVersion == keyring.CurrentVersion
            ? new DoctorCheckDto("master_key_confirmation", "Master key backup confirmed", "ok", $"Version {keyring.CurrentVersion} confirmed on {confirmation.ConfirmedAt.UtcDateTime:yyyy-MM-dd}.")
            : new DoctorCheckDto("master_key_confirmation", "Master key backup confirmed", "warn", $"Off-host backup of master key version {keyring.CurrentVersion} has not been confirmed."));

        // 9. Last restore verification drill
        var lastVerify = await ResilienceStore.GetLastVerifyAsync(db, ct);
        if (lastVerify is null)
            checks.Add(new DoctorCheckDto("restore_drill", "Restore verification drill", "warn", "No restore verification drill has been run yet."));
        else if (lastVerify.Status != "succeeded")
            checks.Add(new DoctorCheckDto("restore_drill", "Restore verification drill", "fail", lastVerify.Error ?? "The last restore verification drill failed."));
        else if (now - lastVerify.At > TimeSpan.FromDays(RestoreDrillMaxAgeDays))
            checks.Add(new DoctorCheckDto("restore_drill", "Restore verification drill", "warn", $"Last succeeded drill was {(int)Math.Floor((now - lastVerify.At).TotalDays)} day(s) ago."));
        else
            checks.Add(new DoctorCheckDto("restore_drill", "Restore verification drill", "ok", $"Succeeded on {lastVerify.At.UtcDateTime:yyyy-MM-dd}."));

        // 10. Dead-man's switch
        var dms = await ResilienceStore.GetDeadManSwitchAsync(db, ct);
        if (!dms.Enabled || !dms.HasUrl)
            checks.Add(new DoctorCheckDto("dead_man_switch", "Dead-man's switch", "warn", "Dead-man's switch is disabled or has no URL configured."));
        else if (dms.LastPingOk == true)
            checks.Add(new DoctorCheckDto("dead_man_switch", "Dead-man's switch", "ok", $"Last heartbeat to {dms.UrlHost ?? "target"} succeeded."));
        else if (dms.LastPingAt is null)
            checks.Add(new DoctorCheckDto("dead_man_switch", "Dead-man's switch", "warn", "Enabled, waiting for first heartbeat."));
        else
            checks.Add(new DoctorCheckDto("dead_man_switch", "Dead-man's switch", "fail", dms.LastPingError ?? "Last heartbeat failed."));

        // 11. Disk usage across active servers
        var activeServers = await LoadActiveServersAsync(db, org, ct);
        checks.Add(await BuildDiskCheckAsync(db, activeServers, ct));

        // 12. Agent certificate expiry
        var expiring = FindExpiringAgents(activeServers, now);
        if (expiring.Any(a => a.Expired || a.ExpiresAt - now <= TimeSpan.FromDays(AgentCertCriticalDays)))
            checks.Add(new DoctorCheckDto("agent_certificates", "Agent certificates", "fail", $"{expiring.Count} agent certificate(s) are expired or expiring within {AgentCertCriticalDays} days."));
        else if (expiring.Count > 0)
            checks.Add(new DoctorCheckDto("agent_certificates", "Agent certificates", "warn", $"{expiring.Count} agent certificate(s) expire within {AgentCertWarnDays} days."));
        else
            checks.Add(new DoctorCheckDto("agent_certificates", "Agent certificates", "ok", "All active agent certificates are valid for more than 7 days."));

        // 13. Dedicated master check
        var (localServer, masterHasWorkloads) = EvaluateMasterRoles(activeServers);
        if (activeServers.Count >= 2 && masterHasWorkloads)
            checks.Add(new DoctorCheckDto("dedicated_master", "Dedicated master", "warn",
                $"Server '{localServer!.Name}' still accepts build/worker workloads alongside {activeServers.Count - 1} other active server(s)."));
        else
            checks.Add(new DoctorCheckDto("dedicated_master", "Dedicated master", "ok",
                activeServers.Count < 2 ? "Single-server installation." : "Master server does not carry build or worker roles."));

        var overall = checks.Any(c => c.Status == "fail") ? "fail" : checks.Any(c => c.Status == "warn") ? "warn" : "ok";
        return TypedResults.Ok(new DoctorResponseDto(now, overall, checks));
    }

    // ---- resilience overview ------------------------------------------------------------------------------------------------------

    private static async Task<Ok<ResilienceOverviewDto>> GetResilienceOverview(
        AetheraDbContext db, MasterKeyring keyring, ICurrentActor actor, IClock clock, CancellationToken ct)
    {
        var org = actor.Org();
        var now = clock.UtcNow;

        var confirmation = await ResilienceStore.GetMasterKeyConfirmationAsync(db, ct);
        var offSite = await LoadOffSiteSummaryAsync(db, org, ct);
        var lastVerify = await ResilienceStore.GetLastVerifyAsync(db, ct);
        var dms = ToDto(await ResilienceStore.GetDeadManSwitchAsync(db, ct));
        var activeServers = await LoadActiveServersAsync(db, org, ct);
        var expiring = FindExpiringAgents(activeServers, now);
        var (localServer, masterHasWorkloads) = EvaluateMasterRoles(activeServers);

        var masterKeyConfirmed = confirmation is not null && confirmation.MasterKeyVersion == keyring.CurrentVersion;
        var offSiteReady = offSite.HasPolicy && offSite.Enabled && offSite.LastSucceededAt is not null;
        var verifyReady = lastVerify?.Status == "succeeded";
        var dmsReady = dms.Enabled && dms.HasUrl && dms.LastPingOk == true;
        var certsReady = expiring.Count == 0;
        var masterReady = activeServers.Count < 2 || !masterHasWorkloads;

        var readyCount = (masterKeyConfirmed ? 1 : 0) + (offSiteReady ? 1 : 0) + (verifyReady ? 1 : 0)
                         + (dmsReady ? 1 : 0) + (certsReady ? 1 : 0) + (masterReady ? 1 : 0);

        return TypedResults.Ok(new ResilienceOverviewDto(
            keyring.CurrentVersion,
            keyring.Versions.Count,
            confirmation?.ConfirmedAt,
            confirmation?.MasterKeyVersion,
            offSite.HasPolicy,
            offSite.Enabled,
            offSite.LastAt,
            offSite.LastStatus,
            lastVerify is null
                ? null
                : new LastVerifyDto(lastVerify.At, lastVerify.Status, lastVerify.RunId, lastVerify.ObjectKey,
                    lastVerify.RawSizeBytes, lastVerify.ArchiveEntries, lastVerify.PgRestoreChecked, lastVerify.Error),
            dms,
            expiring,
            activeServers.Count >= 2 && masterHasWorkloads,
            activeServers.Count,
            localServer?.Id,
            localServer?.Roles ?? [],
            readyCount,
            TotalChecks: 6));
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------------------

    private sealed record ServerRow(Guid Id, string Name, ServerTransport Transport, List<ServerRole> Roles, DateTimeOffset? CertExpiresAt);

    private sealed record OffSiteSummary(bool HasPolicy, bool Enabled, DateTimeOffset? LastAt, string? LastStatus, DateTimeOffset? LastSucceededAt);

    private static DeadManSwitchDto ToDto(DeadManSwitchSetting s) =>
        new(s.Enabled, s.IntervalSeconds, s.HasUrl, s.UrlHost, s.LastPingAt, s.LastPingOk, s.LastPingError);

    private static Task<List<ServerRow>> LoadActiveServersAsync(AetheraDbContext db, Guid org, CancellationToken ct) =>
        db.Servers.AsNoTracking()
            .Where(s => s.OrganizationId == org && s.Lifecycle == ServerLifecycle.Active)
            .Select(s => new ServerRow(s.Id, s.Name, s.Transport, s.Roles, s.CertExpiresAt))
            .ToListAsync(ct);

    private static async Task<OffSiteSummary> LoadOffSiteSummaryAsync(AetheraDbContext db, Guid org, CancellationToken ct)
    {
        var policy = await db.BackupPolicies.AsNoTracking()
            .Where(p => p.OrganizationId == org && p.Kind == BackupKind.ControlPlane)
            .Select(p => new { p.Id, p.Enabled })
            .FirstOrDefaultAsync(ct);
        if (policy is null) return new OffSiteSummary(false, false, null, null, null);

        var latest = await db.BackupRuns.AsNoTracking()
            .Where(r => r.PolicyId == policy.Id)
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => new { At = r.FinishedAt ?? r.CreatedAt, r.Status })
            .FirstOrDefaultAsync(ct);
        var lastSucceeded = await db.BackupRuns.AsNoTracking()
            .Where(r => r.PolicyId == policy.Id && r.Status == BackupRunStatus.Succeeded && r.PrunedAt == null)
            .MaxAsync(r => r.FinishedAt, ct);

        return new OffSiteSummary(true, policy.Enabled, latest?.At, latest?.Status.ToString().ToLowerInvariant(), lastSucceeded);
    }

    private static List<ExpiringAgentDto> FindExpiringAgents(List<ServerRow> servers, DateTimeOffset now)
    {
        var result = new List<ExpiringAgentDto>();
        foreach (var s in servers)
        {
            if (s.Transport != ServerTransport.Agent || s.CertExpiresAt is not { } expiresAt) continue;
            var remaining = expiresAt - now;
            if (remaining > TimeSpan.FromDays(AgentCertWarnDays)) continue;
            var expired = remaining <= TimeSpan.Zero;
            var days = expired ? 0 : Math.Max(0, (int)Math.Floor(remaining.TotalDays));
            result.Add(new ExpiringAgentDto(s.Id, s.Name, expiresAt, days, expired));
        }

        return result.OrderBy(a => a.ExpiresAt).ToList();
    }

    private static (ServerRow? Local, bool HasWorkloadRoles) EvaluateMasterRoles(List<ServerRow> servers)
    {
        var local = servers.FirstOrDefault(s => string.Equals(s.Name, LocalServerEnabler.ServerName, StringComparison.OrdinalIgnoreCase))
                    ?? servers.FirstOrDefault(s => s.Roles.Contains(ServerRole.Master));
        var hasWorkloadRoles = local is not null
                               && (local.Roles.Count == 0
                                   || local.Roles.Contains(ServerRole.Worker)
                                   || local.Roles.Contains(ServerRole.Build));
        return (local, hasWorkloadRoles);
    }

    private static async Task<DoctorCheckDto> BuildDiskCheckAsync(AetheraDbContext db, List<ServerRow> activeServers, CancellationToken ct)
    {
        if (activeServers.Count == 0)
            return new DoctorCheckDto("disk_usage", "Server disk usage", "ok", "No active servers.");

        var ids = activeServers.Select(s => s.Id).ToList();
        var cutoff = DateTimeOffset.UtcNow.AddHours(-1);
        var samples = await db.MetricSamples.AsNoTracking()
            .Where(m => ids.Contains(m.ServerId) && m.ContainerId == null && m.Resolution == MetricResolution.Raw && m.Timestamp >= cutoff && m.DiskTotalBytes > 0 && m.DiskUsedBytes != null)
            .OrderByDescending(m => m.Timestamp)
            .Select(m => new { m.ServerId, m.DiskUsedBytes, m.DiskTotalBytes, m.Timestamp })
            .ToListAsync(ct);

        var latestByServer = samples
            .GroupBy(s => s.ServerId)
            .Select(g => g.First())
            .ToList();
        if (latestByServer.Count == 0)
            return new DoctorCheckDto("disk_usage", "Server disk usage", "ok", "No disk metrics reported yet.");

        var names = activeServers.ToDictionary(s => s.Id, s => s.Name);
        var highest = latestByServer
            .Select(s => (Name: names.GetValueOrDefault(s.ServerId, s.ServerId.ToString()), Percent: s.DiskUsedBytes!.Value * 100.0 / s.DiskTotalBytes!.Value))
            .OrderByDescending(x => x.Percent)
            .First();

        var formatted = highest.Percent.ToString("0.#", CultureInfo.InvariantCulture) + "%";
        if (highest.Percent >= 92)
            return new DoctorCheckDto("disk_usage", "Server disk usage", "fail", $"Highest disk usage is {formatted} on {highest.Name}.");
        if (highest.Percent >= 85)
            return new DoctorCheckDto("disk_usage", "Server disk usage", "warn", $"Highest disk usage is {formatted} on {highest.Name}.");
        return new DoctorCheckDto("disk_usage", "Server disk usage", "ok", $"Highest disk usage is {formatted} on {highest.Name}.");
    }

    private static string FormatAge(TimeSpan age) =>
        age.TotalDays >= 1 ? $"{(int)Math.Floor(age.TotalDays)}d {age.Hours}h"
            : age.TotalHours >= 1 ? $"{(int)Math.Floor(age.TotalHours)}h {age.Minutes}m"
            : $"{Math.Max(0, (int)Math.Floor(age.TotalMinutes))}m";
}
