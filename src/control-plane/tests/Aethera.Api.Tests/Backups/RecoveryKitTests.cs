using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Aethera.Api.HostCommands;
using Aethera.Domain.Transport;
using Aethera.Infrastructure.Backups;
using Aethera.Infrastructure.Crypto;

namespace Aethera.Api.Tests.Backups;

public sealed class RecoveryKitTests : IDisposable
{
    private const int FastIterations = 100_000;
    private const string Passphrase = "correct-horse-battery-staple-42";
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "aethera-ark-tests-" + Guid.NewGuid().ToString("N"));

    public RecoveryKitTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
    }

    private static MasterKeyring CreateKeyring() => new(
        new Dictionary<int, byte[]>
        {
            [1] = Enumerable.Range(0, 32).Select(i => (byte)(i + 1)).ToArray(),
            [2] = Enumerable.Range(0, 32).Select(i => (byte)(i + 101)).ToArray(),
        },
        currentVersion: 2);

    private static RecoveryKitManifest CreateManifest(MasterKeyring keyring, bool includeCreds) => new(
        RecoveryKit.FormatString,
        new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero),
        "0.3.0",
        "cp1.example.com:9443",
        ["cp2.example.com:9443"],
        new string('a', 64),
        keyring.CurrentVersion,
        RecoveryKit.ExportMasterKeys(keyring),
        new RecoveryKitBackupDestination(
            "https://s3.example.com",
            "auto",
            "aethera-backups",
            "prod",
            ForcePathStyle: false,
            AccessKeyId: includeCreds ? "AKIAEXAMPLE" : null,
            SecretAccessKey: includeCreds ? "super-secret-s3-value" : null));

    [Fact]
    public async Task Round_trips_manifest_with_and_without_s3_credentials()
    {
        using var keyring = CreateKeyring();
        var withoutCreds = CreateManifest(keyring, includeCreds: false);
        var sealedWithout = await RecoveryKit.EncryptManifestAsync(withoutCreds, Passphrase, iterations: FastIterations);

        Assert.Equal("ARK1", Encoding.ASCII.GetString(sealedWithout, 0, 4));
        Assert.Equal(RecoveryKit.CurrentVersion, sealedWithout[4]);
        Assert.Equal((uint)FastIterations, BinaryPrimitives.ReadUInt32BigEndian(sealedWithout.AsSpan(5, 4)));

        using (var plainStream = new MemoryStream())
        {
            await RecoveryKit.DecryptAsync(new MemoryStream(sealedWithout), plainStream, Passphrase);
            var json = Encoding.UTF8.GetString(plainStream.ToArray());
            using var doc = JsonDocument.Parse(json);
            Assert.Equal("aethera-recovery-kit/v1", doc.RootElement.GetProperty("format").GetString());
            Assert.False(doc.RootElement.GetProperty("backupDestination").TryGetProperty("secretAccessKey", out _));
            Assert.False(doc.RootElement.GetProperty("backupDestination").TryGetProperty("accessKeyId", out _));
            Assert.Equal(2, doc.RootElement.GetProperty("masterKeys").EnumerateObject().Count());
        }

        var withCreds = CreateManifest(keyring, includeCreds: true);
        var sealedWith = await RecoveryKit.EncryptManifestAsync(withCreds, Passphrase, iterations: FastIterations);
        var restored = await RecoveryKit.DecryptManifestAsync(new MemoryStream(sealedWith), Passphrase);
        Assert.Equal(withCreds.PublicEndpoint, restored.PublicEndpoint);
        Assert.Equal(withCreds.AdditionalEndpoints, restored.AdditionalEndpoints);
        Assert.Equal(withCreds.CaFingerprintSha256, restored.CaFingerprintSha256);
        Assert.Equal(withCreds.MasterKeyVersion, restored.MasterKeyVersion);
        Assert.Equal(withCreds.MasterKeys, restored.MasterKeys);
        Assert.Equal("AKIAEXAMPLE", restored.BackupDestination!.AccessKeyId);
        Assert.Equal("super-secret-s3-value", restored.BackupDestination.SecretAccessKey);
    }

    [Fact]
    public async Task Rejects_wrong_passphrase_bad_magic_bad_version_bad_iterations_and_truncation()
    {
        using var keyring = CreateKeyring();
        var data = await RecoveryKit.EncryptManifestAsync(CreateManifest(keyring, false), Passphrase, iterations: FastIterations);

        await Assert.ThrowsAsync<RecoveryKitException>(() => RecoveryKit.DecryptManifestAsync(new MemoryStream(data), "wrong-passphrase-123"));

        var badMagic = (byte[])data.Clone();
        badMagic[0] = (byte)'X';
        await Assert.ThrowsAsync<RecoveryKitException>(() => RecoveryKit.DecryptManifestAsync(new MemoryStream(badMagic), Passphrase));

        var badVersion = (byte[])data.Clone();
        badVersion[4] = 0x02;
        await Assert.ThrowsAsync<RecoveryKitException>(() => RecoveryKit.DecryptManifestAsync(new MemoryStream(badVersion), Passphrase));

        var lowIter = (byte[])data.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(lowIter.AsSpan(5, 4), 1000);
        await Assert.ThrowsAsync<RecoveryKitException>(() => RecoveryKit.DecryptManifestAsync(new MemoryStream(lowIter), Passphrase));

        var highIter = (byte[])data.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(highIter.AsSpan(5, 4), 6_000_000);
        await Assert.ThrowsAsync<RecoveryKitException>(() => RecoveryKit.DecryptManifestAsync(new MemoryStream(highIter), Passphrase));

        var tamperedIter = (byte[])data.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(tamperedIter.AsSpan(5, 4), FastIterations + 1);
        await Assert.ThrowsAsync<RecoveryKitException>(() => RecoveryKit.DecryptManifestAsync(new MemoryStream(tamperedIter), Passphrase));

        var truncatedHeader = data[..20];
        await Assert.ThrowsAsync<RecoveryKitException>(() => RecoveryKit.DecryptManifestAsync(new MemoryStream(truncatedHeader), Passphrase));

        var truncatedBody = data[..^10];
        await Assert.ThrowsAsync<RecoveryKitException>(() => RecoveryKit.DecryptManifestAsync(new MemoryStream(truncatedBody), Passphrase));
    }

    [Fact]
    public async Task RecoveryKitDecryptCommand_supports_env_and_stdin_passphrase_and_never_leaks_secrets()
    {
        using var keyring = CreateKeyring();
        var data = await RecoveryKit.EncryptManifestAsync(CreateManifest(keyring, includeCreds: true), Passphrase, iterations: FastIterations);
        var kitPath = Path.Combine(_tempDir, "kit.ark");
        var outPath = Path.Combine(_tempDir, "kit.json");
        await File.WriteAllBytesAsync(kitPath, data);

        // Passphrase via environment variable, output to file.
        var stderrEnv = new StringWriter();
        var exitEnv = await RecoveryKitDecryptCommand.RunAsync(
            [kitPath, outPath],
            TextReader.Null,
            stderrEnv,
            getEnv: k => k == RecoveryKitDecryptCommand.PassphraseEnvVar ? Passphrase : null);
        Assert.Equal(0, exitEnv);
        Assert.DoesNotContain(Passphrase, stderrEnv.ToString());
        Assert.DoesNotContain("super-secret-s3-value", stderrEnv.ToString());
        Assert.Contains("aethera-recovery-kit/v1", await File.ReadAllTextAsync(outPath));

        // Passphrase via stdin when input is a file, output to stdout.
        var stderrStdin = new StringWriter();
        using var stdout = new MemoryStream();
        var exitStdin = await RecoveryKitDecryptCommand.RunAsync(
            [kitPath, "-"],
            new StringReader(Passphrase + "\n"),
            stderrStdin,
            getEnv: _ => null,
            stdoutStream: stdout);
        Assert.Equal(0, exitStdin);
        Assert.Contains("cp1.example.com:9443", Encoding.UTF8.GetString(stdout.ToArray()));
        Assert.DoesNotContain(Passphrase, stderrStdin.ToString());

        // Reading kit from stdin requires env var (cannot share stdin with passphrase).
        var stderrBad = new StringWriter();
        var exitBad = await RecoveryKitDecryptCommand.RunAsync(
            ["-", "-"],
            new StringReader(Passphrase + "\n"),
            stderrBad,
            getEnv: _ => null,
            stdinStream: new MemoryStream(data),
            stdoutStream: new MemoryStream());
        Assert.Equal(2, exitBad);
    }

    [Fact]
    public async Task BackupDownloadCommand_selects_latest_control_plane_dump_and_never_prints_secret()
    {
        var store = new FakeObjectStore();
        var oldKey = "prod/11111111/aethera/controlplane/20261201T030000Z-aaaa1111.pgdump.aeb";
        var newKey = "prod/11111111/aethera/controlplane/20261202T030000Z-bbbb2222.pgdump.aeb";
        var workloadKey = "prod/11111111/app-12345678/database/20261203T030000Z-cccc3333.pgdump.aeb";
        store.Uploaded[oldKey] = Encoding.UTF8.GetBytes("old");
        store.LastModified[oldKey] = new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero);
        store.Uploaded[newKey] = Encoding.UTF8.GetBytes("new-payload");
        store.LastModified[newKey] = new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero);
        store.Uploaded[workloadKey] = Encoding.UTF8.GetBytes("workload");
        store.LastModified[workloadKey] = new DateTimeOffset(2026, 12, 3, 3, 0, 0, TimeSpan.Zero);

        const string secretKey = "never-print-this-secret-access-key";
        var env = new Dictionary<string, string?>
        {
            ["AETHERA_S3_ENDPOINT"] = "https://s3.example.com",
            ["AETHERA_S3_BUCKET"] = "backups",
            ["AETHERA_S3_ACCESS_KEY_ID"] = "AKIA-TEST",
            ["AETHERA_S3_SECRET_ACCESS_KEY"] = secretKey,
            ["AETHERA_S3_PREFIX"] = "prod",
        };

        var stderr = new StringWriter();
        using var stdout = new MemoryStream();
        var exit = await BackupDownloadCommand.RunAsync(["latest", "-"], stderr, k => env.GetValueOrDefault(k), store, stdout);

        Assert.Equal(0, exit);
        Assert.Equal("new-payload", Encoding.UTF8.GetString(stdout.ToArray()));
        Assert.Contains(newKey, stderr.ToString());
        Assert.DoesNotContain(secretKey, stderr.ToString());

        // Missing required env returns usage error without throwing.
        var stderrMissing = new StringWriter();
        Assert.Equal(2, await BackupDownloadCommand.RunAsync(["latest", "-"], stderrMissing, _ => null, store));
    }

    [Fact]
    public void SelectLatestControlPlaneBackup_handles_prefix_and_root_paths_with_key_tiebreaker()
    {
        var t = new DateTimeOffset(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);
        var items = new[]
        {
            new StoredBackupObject("aethera/controlplane/20261220T030000Z-aaaa.pgdump.aeb", 10, t),
            new StoredBackupObject("aethera/controlplane/20261220T030000Z-zzzz.pgdump.aeb", 10, t),
            new StoredBackupObject("org/aethera/controlplane/20261220T030000Z-bbbb.tar.gz.aeb", 10, t.AddHours(1)),
        };

        Assert.Equal("aethera/controlplane/20261220T030000Z-zzzz.pgdump.aeb", BackupDownloadCommand.SelectLatestControlPlaneBackup(items)!.Key);
    }

    [Fact]
    public async Task BackupVerifyCommand_reports_decrypted_byte_count_and_fails_on_tampering()
    {
        var payload = Encoding.UTF8.GetBytes("postgres-dump-sample-payload");
        var keyBytes = Enumerable.Range(0, 32).Select(i => (byte)(i + 7)).ToArray();
        using var keyringForEncrypt = new MasterKeyring(new Dictionary<int, byte[]> { [1] = keyBytes }, 1);
        var streamKey = BackupKeys.Current(keyringForEncrypt);

        var file = Path.Combine(_tempDir, "backup.pgdump.aeb");
        await using (var output = File.Create(file))
            await Aeb1Encryptor.EncryptAsync(new MemoryStream(payload), output, streamKey.Key, streamKey.KeyId);

        var stderr = new StringWriter();
        var ok = await BackupVerifyCommand.RunAsync([file], stderr, () => Task.FromResult(new MasterKeyring(new Dictionary<int, byte[]> { [1] = keyBytes }, 1)));
        Assert.Equal(0, ok);
        Assert.Contains(payload.Length.ToString(), stderr.ToString());

        // Tamper last byte (GCM tag) -> fails non-zero.
        var bytes = await File.ReadAllBytesAsync(file);
        bytes[^1] ^= 0xFF;
        await File.WriteAllBytesAsync(file, bytes);
        var stderrBad = new StringWriter();
        var fail = await BackupVerifyCommand.RunAsync([file], stderrBad, () => Task.FromResult(new MasterKeyring(new Dictionary<int, byte[]> { [1] = keyBytes }, 1)));
        Assert.Equal(1, fail);
    }

    [Fact]
    public void PgRestoreLister_counts_only_toc_entries()
    {
        const string toc = """
            ;
            ; Archive created at 2026-12-22 03:00:00 UTC
            ;     dbname: aethera
            ;
            1234; 0 0 ENCODING - ENCODING
            1235; 0 0 STDSTRINGS - STDSTRINGS
            1236; 1259 16384 TABLE public servers aethera
            
            """;
        Assert.Equal(3, PgRestoreLister.CountTocEntries(toc));
    }
}
