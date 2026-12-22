using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aethera.Infrastructure.Crypto;

namespace Aethera.Infrastructure.Backups;

/// <summary>Optional S3 backup destination metadata included in a recovery kit manifest.</summary>
public sealed record RecoveryKitBackupDestination(
    string Endpoint,
    string? Region,
    string Bucket,
    string? PathPrefix,
    bool ForcePathStyle,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AccessKeyId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SecretAccessKey = null);

/// <summary>Plaintext JSON manifest encrypted inside an <c>ARK1</c> recovery kit (ADR 0014).</summary>
public sealed record RecoveryKitManifest(
    string Format,
    DateTimeOffset CreatedAt,
    string Version,
    string PublicEndpoint,
    IReadOnlyList<string> AdditionalEndpoints,
    string CaFingerprintSha256,
    int MasterKeyVersion,
    Dictionary<string, string> MasterKeys,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RecoveryKitBackupDestination? BackupDestination = null);

/// <summary>A recovery kit that cannot be read or written: bad format, unsupported version, invalid parameters, wrong passphrase, or truncation.</summary>
public sealed class RecoveryKitException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Encrypted recovery kit format <c>ARK1</c> (ADR 0014):
/// <code>
/// "ARK1" (4 bytes) | version (0x01, 1 byte) | iterations (uint32 BE) | salt (32 random bytes) | AEB1 stream (keyId = "ark1")
/// </code>
/// The AEB1 stream key is derived with <c>PBKDF2-HMAC-SHA256(passphrase, salt, iterations, 32)</c>.
/// Exception messages never contain passphrase or key material.
/// </summary>
public static class RecoveryKit
{
    public const string FormatString = "aethera-recovery-kit/v1";
    public const byte CurrentVersion = 0x01;
    public const int DefaultIterations = 600_000;
    public const int MinIterations = 100_000;
    public const int MaxIterations = 5_000_000;
    public const int SaltLength = 32;
    public const int HeaderLength = 4 + 1 + 4 + SaltLength;
    public const string Aeb1KeyId = "ark1";

    private static readonly byte[] MagicBytes = "ARK1"u8.ToArray();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Exports all configured keyring entries as <c>version -&gt; base64(key)</c>.</summary>
    public static Dictionary<string, string> ExportMasterKeys(MasterKeyring keyring)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var version in keyring.Versions.OrderBy(v => v))
        {
            if (keyring.TryGet(version, out var key))
                result[version.ToString(CultureInfo.InvariantCulture)] = Convert.ToBase64String(key);
        }

        return result;
    }

    public static async Task<byte[]> EncryptManifestAsync(
        RecoveryKitManifest manifest, string passphrase, int iterations = DefaultIterations, byte[]? salt = null, CancellationToken cancellationToken = default)
    {
        using var plain = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(manifest, Json));
        using var output = new MemoryStream();
        await EncryptAsync(plain, output, passphrase, iterations, salt, cancellationToken);
        return output.ToArray();
    }

    public static async Task EncryptAsync(
        Stream plaintext, Stream ciphertext, string passphrase, int iterations = DefaultIterations, byte[]? salt = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(passphrase)) throw new RecoveryKitException("A passphrase is required.");
        if (iterations is < MinIterations or > MaxIterations)
            throw new RecoveryKitException($"PBKDF2 iterations must be between {MinIterations} and {MaxIterations}.");
        if (salt is not null && salt.Length != SaltLength)
            throw new RecoveryKitException($"The salt must be {SaltLength} bytes.");

        var saltBytes = salt is not null ? (byte[])salt.Clone() : RandomNumberGenerator.GetBytes(SaltLength);
        var header = new byte[HeaderLength];
        MagicBytes.CopyTo(header, 0);
        header[4] = CurrentVersion;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(5, 4), (uint)iterations);
        saltBytes.CopyTo(header.AsSpan(9, SaltLength));

        var passphraseBytes = Encoding.UTF8.GetBytes(passphrase);
        byte[]? derivedKey = null;
        try
        {
            derivedKey = Rfc2898DeriveBytes.Pbkdf2(passphraseBytes, saltBytes, iterations, HashAlgorithmName.SHA256, Aeb1.KeyLength);
            await ciphertext.WriteAsync(header, cancellationToken);
            await Aeb1Encryptor.EncryptAsync(plaintext, ciphertext, derivedKey, Aeb1KeyId, cancellationToken: cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passphraseBytes);
            if (derivedKey is not null) CryptographicOperations.ZeroMemory(derivedKey);
        }
    }

    public static async Task<long> DecryptAsync(Stream input, Stream output, string passphrase, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(passphrase)) throw new RecoveryKitException("A passphrase is required.");

        var header = new byte[HeaderLength];
        if (await Aeb1Encryptor.FillAsync(input, header, cancellationToken) != HeaderLength)
            throw new RecoveryKitException("The recovery kit file is truncated: its header is incomplete.");
        if (!header.AsSpan(0, 4).SequenceEqual(MagicBytes))
            throw new RecoveryKitException("This is not an Aethera recovery kit (ARK1) file.");
        if (header[4] != CurrentVersion)
            throw new RecoveryKitException($"Unsupported recovery kit version: 0x{header[4]:x2}.");

        var iterations = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(5, 4));
        if (iterations is < MinIterations or > MaxIterations)
            throw new RecoveryKitException($"The recovery kit iteration count ({iterations}) is outside the allowed range ({MinIterations}..{MaxIterations}).");

        var salt = header.AsSpan(9, SaltLength).ToArray();
        var passphraseBytes = Encoding.UTF8.GetBytes(passphrase);
        byte[]? derivedKey = null;
        try
        {
            derivedKey = Rfc2898DeriveBytes.Pbkdf2(passphraseBytes, salt, (int)iterations, HashAlgorithmName.SHA256, Aeb1.KeyLength);
            var keyRef = derivedKey;
            return await Aeb1Decryptor.DecryptAsync(input, output, keyId => keyId == Aeb1KeyId ? keyRef : null, cancellationToken);
        }
        catch (Aeb1Exception ex)
        {
            throw new RecoveryKitException("The recovery kit could not be decrypted: the passphrase is wrong, or the file is damaged or truncated.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passphraseBytes);
            if (derivedKey is not null) CryptographicOperations.ZeroMemory(derivedKey);
        }
    }

    public static async Task<RecoveryKitManifest> DecryptManifestAsync(Stream input, string passphrase, CancellationToken cancellationToken = default)
    {
        using var plain = new MemoryStream();
        await DecryptAsync(input, plain, passphrase, cancellationToken);
        plain.Position = 0;
        try
        {
            return await JsonSerializer.DeserializeAsync<RecoveryKitManifest>(plain, Json, cancellationToken)
                   ?? throw new RecoveryKitException("The recovery kit manifest is empty.");
        }
        catch (JsonException ex)
        {
            throw new RecoveryKitException("The recovery kit manifest is not valid JSON.", ex);
        }
    }
}
