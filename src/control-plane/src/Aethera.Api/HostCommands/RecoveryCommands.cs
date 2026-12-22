using Aethera.Api.Features.Backups;
using Aethera.Domain.Transport;
using Aethera.Infrastructure.Backups;
using Aethera.Infrastructure.Crypto;

namespace Aethera.Api.HostCommands;

/// <summary>
/// <c>dotnet Aethera.Api.dll recovery-kit-decrypt &lt;in|-&gt; &lt;out|-&gt;</c>: decrypts an <c>ARK1</c> recovery kit JSON manifest.
/// Reads the passphrase from <c>AETHERA_RECOVERY_PASSPHRASE</c> or, when <c>in</c> is not <c>-</c>, the first line of stdin (never argv).
/// </summary>
public static class RecoveryKitDecryptCommand
{
    public const string Name = "recovery-kit-decrypt";
    public const string PassphraseEnvVar = "AETHERA_RECOVERY_PASSPHRASE";

    public static async Task<int> RunAsync(
        string[] args,
        TextReader stdinReader,
        TextWriter error,
        Func<string, string?>? getEnv = null,
        Stream? stdinStream = null,
        Stream? stdoutStream = null)
    {
        if (args.Length != 2)
        {
            await error.WriteLineAsync($"usage: {Name} <recovery kit file or -> <output file or ->");
            return 2;
        }

        getEnv ??= Environment.GetEnvironmentVariable;
        var passphrase = getEnv(PassphraseEnvVar);
        if (string.IsNullOrEmpty(passphrase))
        {
            if (args[0] == "-")
            {
                await error.WriteLineAsync($"{Name}: set {PassphraseEnvVar} when reading the recovery kit from standard input.");
                return 2;
            }

            passphrase = (await stdinReader.ReadLineAsync())?.TrimEnd('\r', '\n');
        }

        if (string.IsNullOrEmpty(passphrase))
        {
            await error.WriteLineAsync($"{Name}: no passphrase provided (set {PassphraseEnvVar} or pipe it on standard input).");
            return 2;
        }

        string? partial = null;
        try
        {
            await using var input = args[0] == "-" ? (stdinStream ?? Console.OpenStandardInput()) : File.OpenRead(args[0]);
            var output = args[1] == "-" ? (stdoutStream ?? Console.OpenStandardOutput()) : CreatePrivateFile(partial = args[1] + ".partial");
            var ownOutput = args[1] != "-" || stdoutStream is null;
            try
            {
                var written = await RecoveryKit.DecryptAsync(input, output, passphrase);
                await output.FlushAsync();
                if (ownOutput) await output.DisposeAsync();
                if (partial is not null)
                {
                    File.Move(partial, args[1], overwrite: true);
                    partial = null;
                }
                await error.WriteLineAsync($"{Name}: decrypted {written} bytes{(args[1] == "-" ? "" : $" into {args[1]}")}.");
                return 0;
            }
            catch
            {
                if (ownOutput) await output.DisposeAsync();
                throw;
            }
        }
        catch (Exception ex) when (ex is RecoveryKitException or Aeb1Exception or IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync($"{Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            if (partial is not null) try { File.Delete(partial); } catch (IOException) { }
        }
    }

    private static FileStream CreatePrivateFile(string path)
    {
        var opts = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, opts);
    }
}

/// <summary>
/// <c>dotnet Aethera.Api.dll backup-download &lt;objectKey|latest&gt; &lt;out|-&gt;</c>: downloads a control-plane backup object from an
/// S3-compatible store configured via <c>AETHERA_S3_*</c> environment variables so the host needs no <c>aws</c> CLI.
/// Never prints credentials.
/// </summary>
public static class BackupDownloadCommand
{
    public const string Name = "backup-download";

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter error,
        Func<string, string?>? getEnv = null,
        IBackupObjectStore? store = null,
        Stream? stdoutStream = null)
    {
        if (args.Length != 2)
        {
            await error.WriteLineAsync($"usage: {Name} <object key or latest> <output file or ->");
            return 2;
        }

        getEnv ??= Environment.GetEnvironmentVariable;
        var endpoint = getEnv("AETHERA_S3_ENDPOINT")?.Trim();
        var region = getEnv("AETHERA_S3_REGION")?.Trim();
        var bucket = getEnv("AETHERA_S3_BUCKET")?.Trim();
        var accessKeyId = getEnv("AETHERA_S3_ACCESS_KEY_ID")?.Trim();
        var secretAccessKey = getEnv("AETHERA_S3_SECRET_ACCESS_KEY");
        var forcePathStyleRaw = getEnv("AETHERA_S3_FORCE_PATH_STYLE")?.Trim();
        var prefix = getEnv("AETHERA_S3_PREFIX")?.Trim();

        if (string.IsNullOrEmpty(endpoint) || string.IsNullOrEmpty(bucket)
            || string.IsNullOrEmpty(accessKeyId) || string.IsNullOrEmpty(secretAccessKey))
        {
            await error.WriteLineAsync(
                $"{Name}: required environment variables: AETHERA_S3_ENDPOINT, AETHERA_S3_BUCKET, AETHERA_S3_ACCESS_KEY_ID, AETHERA_S3_SECRET_ACCESS_KEY.");
            return 2;
        }

        var forcePathStyle = bool.TryParse(forcePathStyleRaw, out var parsed) && parsed;
        var target = new S3Target(endpoint, string.IsNullOrEmpty(region) ? null : region, bucket, accessKeyId, new SecretValue(secretAccessKey), forcePathStyle);
        store ??= new S3BackupObjectStore();

        var requestedKey = args[0];
        var outPath = args[1];
        string? tempFile = null;
        string? partial = null;
        try
        {
            string selectedKey;
            if (string.Equals(requestedKey, "latest", StringComparison.Ordinal))
            {
                var objects = await store.ListObjectsAsync(target, prefix ?? "", CancellationToken.None);
                var latest = SelectLatestControlPlaneBackup(objects);
                if (latest is null)
                {
                    await error.WriteLineAsync($"{Name}: no control-plane backup (.pgdump.aeb) found under prefix '{prefix ?? ""}'.");
                    return 1;
                }

                selectedKey = latest.Key;
            }
            else
            {
                selectedKey = requestedKey;
            }

            if (outPath == "-")
            {
                tempFile = Path.Combine(Path.GetTempPath(), $"aethera-dl-{Guid.NewGuid():N}.aeb");
                await store.DownloadFileAsync(target, selectedKey, tempFile, CancellationToken.None);
                await using (var input = File.OpenRead(tempFile))
                {
                    var output = stdoutStream ?? Console.OpenStandardOutput();
                    await input.CopyToAsync(output);
                    await output.FlushAsync();
                }
            }
            else
            {
                partial = outPath + ".partial";
                await store.DownloadFileAsync(target, selectedKey, partial, CancellationToken.None);
                File.Move(partial, outPath, overwrite: true);
                partial = null;
            }

            await error.WriteLineAsync(selectedKey);
            return 0;
        }
        catch (Exception ex) when (ex is Amazon.Runtime.AmazonServiceException or Amazon.Runtime.AmazonClientException
                                       or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            if (partial is not null) try { File.Delete(partial); } catch (IOException) { }
            await error.WriteLineAsync($"{Name}: {S3BackupObjectStore.Describe(ex)}");
            return 1;
        }
        finally
        {
            if (tempFile is not null) try { File.Delete(tempFile); } catch (IOException) { }
        }
    }

    /// <summary>Selects the newest control-plane dump (<c>aethera/controlplane/...pgdump.aeb</c>) by <c>LastModified</c>, then key.</summary>
    public static StoredBackupObject? SelectLatestControlPlaneBackup(IEnumerable<StoredBackupObject> objects) =>
        objects
            .Where(o => (o.Key.Contains("/aethera/controlplane/", StringComparison.Ordinal)
                         || o.Key.StartsWith("aethera/controlplane/", StringComparison.Ordinal))
                        && o.Key.EndsWith(".pgdump.aeb", StringComparison.Ordinal))
            .OrderByDescending(o => o.LastModified)
            .ThenByDescending(o => o.Key, StringComparer.Ordinal)
            .FirstOrDefault();
}

/// <summary>
/// <c>dotnet Aethera.Api.dll backup-verify &lt;in|-&gt;</c>: authenticates and decrypts an AEB1 backup against the configured master keyring,
/// discarding the plaintext to <see cref="Stream.Null"/> and printing the byte count to stderr.
/// </summary>
public static class BackupVerifyCommand
{
    public const string Name = "backup-verify";

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter error,
        Func<Task<MasterKeyring>>? loadKeyring = null,
        Stream? stdinStream = null)
    {
        if (args.Length != 1)
        {
            await error.WriteLineAsync($"usage: {Name} <encrypted backup file or ->");
            return 2;
        }

        MasterKeyring keyring;
        try
        {
            keyring = await (loadKeyring ?? BackupDecryptCommand.LoadKeyringAsync)();
        }
        catch (InvalidOperationException ex)
        {
            await error.WriteLineAsync($"{Name}: {ex.Message}");
            return 1;
        }

        try
        {
            await using var input = args[0] == "-" ? (stdinStream ?? Console.OpenStandardInput()) : File.OpenRead(args[0]);
            var decrypted = await Aeb1Decryptor.DecryptAsync(input, Stream.Null, keyId => BackupKeys.TryForKeyId(keyring, keyId, out var key) ? key!.Key : null);
            await error.WriteLineAsync($"{Name}: verified {decrypted} bytes.");
            return 0;
        }
        catch (Exception ex) when (ex is Aeb1Exception or IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync($"{Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            keyring.Dispose();
        }
    }
}
