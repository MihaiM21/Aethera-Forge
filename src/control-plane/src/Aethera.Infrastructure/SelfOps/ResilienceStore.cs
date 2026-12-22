using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aethera.Domain;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Aethera.Infrastructure.SelfOps;

/// <summary>Stored configuration and last ping status of the external dead-man's switch heartbeat (ADR 0014).</summary>
public sealed record DeadManSwitchSetting(
    bool Enabled = false,
    int IntervalSeconds = DeadManSwitchSetting.DefaultIntervalSeconds,
    byte[]? UrlCiphertext = null,
    byte[]? UrlNonce = null,
    int? UrlKeyVersion = null,
    byte[]? UrlWrappedDataKey = null,
    byte[]? UrlWrappedDataKeyNonce = null,
    string? UrlHost = null,
    DateTimeOffset? LastPingAt = null,
    int? LastPingStatus = null,
    string? LastPingError = null)
{
    public const int MinIntervalSeconds = 30;
    public const int MaxIntervalSeconds = 3600;
    public const int DefaultIntervalSeconds = 60;

    public bool HasUrl => UrlCiphertext is { Length: > 0 } && UrlNonce is { Length: > 0 } && UrlKeyVersion is not null;

    public bool? LastPingOk => LastPingStatus is >= 200 and < 300 ? true : LastPingAt is not null ? false : null;
}

/// <summary>Stored confirmation that an administrator verified an off-host copy of the master keyring (ADR 0014).</summary>
public sealed record MasterKeyConfirmationSetting(DateTimeOffset ConfirmedAt, int MasterKeyVersion, Guid? ConfirmedByUserId);

/// <summary>Outcome of the most recent control-plane backup restore verification drill (ADR 0014).</summary>
public sealed record LastVerifySetting(
    DateTimeOffset At,
    string Status,
    Guid? RunId,
    string? ObjectKey,
    long? RawSizeBytes,
    int? ArchiveEntries,
    bool PgRestoreChecked,
    string? Error);

/// <summary>
/// Typed read/write helpers over <c>instance_settings</c> for ADR 0014 resilience keys. No database migration is required.
/// </summary>
public static class ResilienceStore
{
    public const string DeadManSwitchKey = "resilience.dead_man_switch";
    public const string DeadManSwitchAssociatedData = "instance_setting:resilience.dead_man_switch";
    public const string MasterKeyConfirmationKey = "resilience.master_key_confirmation";
    public const string LastVerifyKey = "resilience.last_verify";
    public const string UpdateChannelKey = "resilience.update_channel";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<DeadManSwitchSetting> GetDeadManSwitchAsync(AetheraDbContext db, CancellationToken cancellationToken) =>
        await GetAsync<DeadManSwitchSetting>(db, DeadManSwitchKey, cancellationToken) ?? new DeadManSwitchSetting();

    public static Task SaveDeadManSwitchAsync(
        AetheraDbContext db, DeadManSwitchSetting setting, Guid? updatedByUserId, DateTimeOffset now, CancellationToken cancellationToken) =>
        SaveAsync(db, DeadManSwitchKey, setting, updatedByUserId, now, cancellationToken);

    /// <summary>Updates only the last-ping fields on the stored dead-man's switch row without clobbering concurrent configuration edits.</summary>
    public static async Task SaveDeadManSwitchPingResultAsync(
        AetheraDbContext db, DateTimeOffset at, int? statusCode, string? error, CancellationToken cancellationToken)
    {
        var current = await GetDeadManSwitchAsync(db, cancellationToken);
        if (!current.HasUrl) return;
        var truncated = error is { Length: > 300 } ? error[..300] : error;
        var updated = current with { LastPingAt = at, LastPingStatus = statusCode, LastPingError = truncated };
        await SaveAsync(db, DeadManSwitchKey, updated, updatedByUserId: null, at, cancellationToken);
    }

    public static Task<MasterKeyConfirmationSetting?> GetMasterKeyConfirmationAsync(AetheraDbContext db, CancellationToken cancellationToken) =>
        GetAsync<MasterKeyConfirmationSetting>(db, MasterKeyConfirmationKey, cancellationToken);

    public static Task SaveMasterKeyConfirmationAsync(
        AetheraDbContext db, MasterKeyConfirmationSetting confirmation, Guid? updatedByUserId, DateTimeOffset now, CancellationToken cancellationToken) =>
        SaveAsync(db, MasterKeyConfirmationKey, confirmation, updatedByUserId, now, cancellationToken);

    public static Task<LastVerifySetting?> GetLastVerifyAsync(AetheraDbContext db, CancellationToken cancellationToken) =>
        GetAsync<LastVerifySetting>(db, LastVerifyKey, cancellationToken);

    public static Task SaveLastVerifyAsync(AetheraDbContext db, LastVerifySetting result, DateTimeOffset now, CancellationToken cancellationToken) =>
        SaveAsync(db, LastVerifyKey, result, updatedByUserId: null, now, cancellationToken);

    public static async Task<string?> GetUpdateChannelAsync(AetheraDbContext db, CancellationToken cancellationToken)
    {
        var raw = await GetAsync<string>(db, UpdateChannelKey, cancellationToken);
        return raw is ReleaseChecker.StableChannel or ReleaseChecker.PrereleaseChannel ? raw : null;
    }

    public static Task SaveUpdateChannelAsync(
        AetheraDbContext db, string channel, Guid? updatedByUserId, DateTimeOffset now, CancellationToken cancellationToken) =>
        SaveAsync(db, UpdateChannelKey, channel, updatedByUserId, now, cancellationToken);

    public static DeadManSwitchSetting WithProtectedUrl(DeadManSwitchSetting current, ISecretProtector protector, string url)
    {
        var trimmed = url.Trim();
        var bytes = Encoding.UTF8.GetBytes(trimmed);
        try
        {
            var protectedValue = protector.Protect(bytes, DeadManSwitchAssociatedData);
            return current with
            {
                UrlCiphertext = protectedValue.Ciphertext,
                UrlNonce = protectedValue.Nonce,
                UrlKeyVersion = protectedValue.KeyVersion,
                UrlWrappedDataKey = protectedValue.WrappedDataKey,
                UrlWrappedDataKeyNonce = protectedValue.WrappedDataKeyNonce,
                UrlHost = SafeHost(trimmed),
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public static DeadManSwitchSetting WithoutUrl(DeadManSwitchSetting current) =>
        current with
        {
            UrlCiphertext = null,
            UrlNonce = null,
            UrlKeyVersion = null,
            UrlWrappedDataKey = null,
            UrlWrappedDataKeyNonce = null,
            UrlHost = null,
            LastPingAt = null,
            LastPingStatus = null,
            LastPingError = null,
        };

    public static string? UnprotectUrl(ISecretProtector protector, DeadManSwitchSetting setting)
    {
        if (!setting.HasUrl) return null;
        var protectedValue = new ProtectedValue(setting.UrlCiphertext!, setting.UrlNonce!, setting.UrlKeyVersion!.Value)
        {
            WrappedDataKey = setting.UrlWrappedDataKey,
            WrappedDataKeyNonce = setting.UrlWrappedDataKeyNonce,
        };
        var plaintext = protector.Unprotect(protectedValue, DeadManSwitchAssociatedData);
        try
        {
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>Host portion only (never scheme, user info, path or query token).</summary>
    public static string? SafeHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host) ? uri.Host : null;

    private static async Task<T?> GetAsync<T>(AetheraDbContext db, string key, CancellationToken cancellationToken)
    {
        var row = await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
        if (row is null) return default;
        try
        {
            return JsonSerializer.Deserialize<T>(row.ValueJson, Json);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static async Task SaveAsync<T>(
        AetheraDbContext db, string key, T value, Guid? updatedByUserId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(value, Json);
        var row = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
        if (row is null)
            db.Settings.Add(new InstanceSetting { Key = key, ValueJson = json, UpdatedAt = now, UpdatedByUserId = updatedByUserId });
        else
        {
            row.ValueJson = json;
            row.UpdatedAt = now;
            row.UpdatedByUserId = updatedByUserId;
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
