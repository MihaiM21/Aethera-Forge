using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Aethera.Api.Tests.Backups;
using Aethera.Api.Tests.Resources;
using Aethera.Domain;
using Aethera.Infrastructure.Backups;
using Aethera.Infrastructure.Crypto;
using Aethera.Infrastructure.Notifications;
using Aethera.Infrastructure.Notifications.Detectors;
using Aethera.Infrastructure.Persistence;
using Aethera.Infrastructure.SelfOps;
using Aethera.Testing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aethera.Api.Tests.SelfOps;

public sealed class ResilienceApiFixture : IDisposable
{
    public ResilienceApiFixture()
    {
        ControlDirectory = Path.Combine(Path.GetTempPath(), "aethera-resilience-api-" + Guid.NewGuid().ToString("N"));
        Store = new FakeObjectStore();
        PgRestore = new FakePgRestoreLister();
        Notifier = new RecordingNotifier();
        Base = new AetheraApiFactory();
        Factory = Jobs.JobsApiFixture.Configure(Base, builder =>
        {
            builder.UseSetting("Aethera:Updates:ControlDirectory", ControlDirectory);
            builder.UseSetting("Aethera:Maintenance:BackupEnabled", "false");
            builder.UseSetting("Aethera:Maintenance:PruneEnabled", "false");
            builder.UseSetting("Aethera:Agents:AutoLocalServer", "false");
            builder.UseSetting("Aethera:Agents:PublicEndpoint", "cp1.example.test:9443");
            builder.UseSetting("Aethera:Agents:AdditionalEndpoints:0", "cp2.example.test:9443");
        }).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IBackupObjectStore>();
            services.AddSingleton<IBackupObjectStore>(Store);
            services.RemoveAll<IPgRestoreLister>();
            services.AddSingleton<IPgRestoreLister>(PgRestore);
            services.RemoveAll<INotifier>();
            services.AddSingleton<INotifier>(Notifier);
            services.RemoveAll<ReleaseChecker>();
            services.AddSingleton(sp => new ReleaseChecker(
                new HttpClient(new ChannelGitHubStub()),
                sp.GetRequiredService<IOptions<UpdateOptions>>(),
                sp.GetRequiredService<IClock>(),
                NullLogger<ReleaseChecker>.Instance)
            { CurrentVersion = "1.0.0" });
        }));
    }

    public AetheraApiFactory Base { get; }
    public WebApplicationFactory<Program> Factory { get; }
    public FakeObjectStore Store { get; }
    public FakePgRestoreLister PgRestore { get; }
    public RecordingNotifier Notifier { get; }
    public string ControlDirectory { get; }

    public async Task<Tenant> NewTenantAsync() => new(Factory, await Factory.SeedIdentityAsync());

    public void Dispose()
    {
        Base.Dispose();
        if (Directory.Exists(ControlDirectory)) Directory.Delete(ControlDirectory, recursive: true);
    }

    public sealed class FakePgRestoreLister : IPgRestoreLister
    {
        private readonly object _gate = new();
        private byte[]? _lastBytes;

        public byte[]? LastBytes
        {
            get { lock (_gate) return _lastBytes; }
        }

        public bool IsAvailable() => true;

        public async Task<PgRestoreListResult> ListAsync(string dumpPath, CancellationToken cancellationToken)
        {
            var bytes = await File.ReadAllBytesAsync(dumpPath, cancellationToken);
            lock (_gate) _lastBytes = bytes;
            return new PgRestoreListResult(Checked: true, Entries: 3, Error: null);
        }
    }

    private sealed class ChannelGitHubStub : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.AbsolutePath.EndsWith("/latest", StringComparison.Ordinal)
                ? """{"tag_name":"v1.1.0","html_url":"https://example.test/1.1.0","prerelease":false,"draft":false,"assets":[]}"""
                : """[{"tag_name":"v1.2.0-rc.1","html_url":"https://example.test/1.2.0-rc.1","prerelease":true,"draft":false,"assets":[]}]""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}

[CollectionDefinition(Name)]
public sealed class ResilienceApiCollection : ICollectionFixture<ResilienceApiFixture>
{
    public const string Name = "resilience-api";
}

[Collection(ResilienceApiCollection.Name)]
public sealed class ResilienceApiTests(ResilienceApiFixture fixture)
{
    [RequiresDatabaseFact]
    public async Task Creating_an_s3_destination_with_backupControlPlane_creates_the_default_policy_once()
    {
        var t = await fixture.NewTenantAsync();
        var created = await t.Admin.PostAsync("/api/v1/backup-destinations", new
        {
            name = Tenant.Unique("r2"),
            endpoint = "https://acct.r2.cloudflarestorage.com",
            region = "auto",
            bucket = "backups",
            accessKeyId = "AKIA-TEST",
            secretAccessKey = "secret-value-12345",
            backupControlPlane = true,
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var policy = await t.Admin.GetJsonAsync("/api/v1/system/backup-policy");
        Assert.NotNull(policy["policy"]);
        Assert.True(policy["policy"]!["enabled"]!.GetValue<bool>());
        Assert.Equal("0 3 * * *", policy["policy"]!["schedule"]!.GetValue<string>());
        Assert.Equal("UTC", policy["policy"]!["timeZone"]!.GetValue<string>());
        Assert.Equal((await created.ReadAsync()).Id(), policy["policy"]!["destinationId"]!.GetValue<string>());
    }

    [RequiresDatabaseFact]
    public async Task Recovery_kit_endpoint_exports_ark1_bundle_and_audits_without_secrets()
    {
        var t = await fixture.NewTenantAsync();
        await t.Admin.PostAsync("/api/v1/backup-destinations", new
        {
            name = Tenant.Unique("r2"),
            endpoint = "https://acct.r2.cloudflarestorage.com",
            bucket = "backups",
            accessKeyId = "AKIA-KIT",
            secretAccessKey = "secret-kit-s3-value",
            backupControlPlane = true,
        });

        Assert.Equal(HttpStatusCode.Forbidden, (await t.Developer.PostAsync("/api/v1/system/recovery-kit", new { passphrase = "valid-passphrase-123" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await t.Admin.PostAsync("/api/v1/system/recovery-kit", new { passphrase = "short" })).StatusCode);

        const string passphrase = "my-strong-recovery-passphrase-42";
        var response = await t.Admin.PostAsync("/api/v1/system/recovery-kit", new { passphrase, includeS3Credentials = false });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/octet-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? "");
        Assert.Contains(".ark", response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName ?? "");

        var arkBytes = await response.Content.ReadAsByteArrayAsync();
        var manifest = await RecoveryKit.DecryptManifestAsync(new MemoryStream(arkBytes), passphrase);
        Assert.Equal(RecoveryKit.FormatString, manifest.Format);
        Assert.Equal("cp1.example.test:9443", manifest.PublicEndpoint);
        Assert.Equal(["cp2.example.test:9443"], manifest.AdditionalEndpoints);
        Assert.NotEmpty(manifest.MasterKeys);
        Assert.Null(manifest.BackupDestination?.SecretAccessKey);

        var audits = await t.AuditAsync(action: "system.recovery_kit_exported");
        Assert.Single(audits);
        var auditJson = audits[0].MetadataJson;
        Assert.DoesNotContain(passphrase, auditJson);
        Assert.DoesNotContain("secret-kit-s3-value", auditJson);
    }

    [RequiresDatabaseFact]
    public async Task Dead_man_switch_encrypts_url_validates_ssrf_and_never_returns_secret_url()
    {
        var t = await fixture.NewTenantAsync();
        const string secretUrl = "https://hc-ping.example.com/private-uuid-999999";

        Assert.Equal(HttpStatusCode.Forbidden, (await t.Developer.GetAsync("/api/v1/system/dead-man-switch")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await t.Admin.PutAsync("/api/v1/system/dead-man-switch", Json.Body(new { enabled = true, url = "http://127.0.0.1/ping" }))).StatusCode);

        var saved = await t.Admin.PutAsync("/api/v1/system/dead-man-switch", Json.Body(new { enabled = true, intervalSeconds = 120, url = secretUrl }));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var dtoText = await saved.Content.ReadAsStringAsync();
        Assert.DoesNotContain("private-uuid-999999", dtoText);
        var dto = JsonNode.Parse(dtoText)!;
        Assert.True(dto["enabled"]!.GetValue<bool>());
        Assert.True(dto["hasUrl"]!.GetValue<bool>());
        Assert.Equal("hc-ping.example.com", dto["targetHost"]!.GetValue<string>());
        Assert.Equal(120, dto["intervalSeconds"]!.GetValue<int>());

        // Omitting url preserves the existing saved url.
        var kept = await (await t.Admin.PutAsync("/api/v1/system/dead-man-switch", Json.Body(new { enabled = true, intervalSeconds = 90 }))).ReadAsync();
        Assert.True(kept["hasUrl"]!.GetValue<bool>());
        Assert.Equal(90, kept["intervalSeconds"]!.GetValue<int>());

        var audits = await t.AuditAsync(action: "system.dead_man_switch_updated");
        Assert.All(audits, a => Assert.DoesNotContain("private-uuid-999999", a.MetadataJson));

        var cleared = await (await t.Admin.PutAsync("/api/v1/system/dead-man-switch", Json.Body(new { enabled = false, clearUrl = true }))).ReadAsync();
        Assert.False(cleared["hasUrl"]!.GetValue<bool>());
    }

    [RequiresDatabaseFact]
    public async Task Master_key_confirm_update_channel_doctor_and_resilience_overview_work()
    {
        var t = await fixture.NewTenantAsync();

        var confirm = await t.Admin.PostAsync("/api/v1/system/master-key/confirm", new { });
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        Assert.Single(await t.AuditAsync(action: "system.master_key_confirmed"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await t.Admin.PutAsync("/api/v1/system/update-channel", Json.Body(new { channel = "nightly" }))).StatusCode);
        var channel = await (await t.Admin.PutAsync("/api/v1/system/update-channel", Json.Body(new { channel = "prerelease" }))).ReadAsync();
        Assert.Equal("prerelease", channel["channel"]!.GetValue<string>());
        Assert.Equal("1.2.0-rc.1", channel["latestVersion"]!.GetValue<string>());
        Assert.Single(await t.AuditAsync(action: "system.update_channel_changed"));

        var version = await t.Viewer.GetJsonAsync("/api/v1/system/version");
        Assert.Equal("prerelease", version["channel"]!.GetValue<string>());
        Assert.NotNull(version["preflight"]);

        var doctor = await t.Admin.GetJsonAsync("/api/v1/system/doctor");
        Assert.NotEmpty(doctor["checks"]!.AsArray());
        Assert.Contains(doctor["checks"]!.AsArray(), c => c!["id"]!.GetValue<string>() == "postgres" && c["status"]!.GetValue<string>() == "ok");

        var resilience = await t.Admin.GetJsonAsync("/api/v1/system/resilience");
        Assert.Equal(6, resilience["totalChecks"]!.GetValue<int>());
        Assert.NotNull(resilience["masterKeyConfirmedAt"]);
    }

    [RequiresDatabaseFact]
    public async Task Verify_endpoint_returns_422_without_backup_and_runs_drill_when_present()
    {
        var t = await fixture.NewTenantAsync();
        await (await t.Admin.PostAsync("/api/v1/system/backup-policy/verify", new { })).AssertProblemAsync(422, "backup.no_control_plane_backup");

        var dest = await t.Admin.CreateAsync("/api/v1/backup-destinations", new
        {
            name = Tenant.Unique("r2"),
            endpoint = "https://acct.r2.cloudflarestorage.com",
            bucket = "backups",
            accessKeyId = "AKIA-TEST",
            secretAccessKey = "secret-verify-value",
            backupControlPlane = true,
        });
        var policyId = (await t.Admin.GetJsonAsync("/api/v1/system/backup-policy"))["policy"]!.Id();

        var objectKey = "org12345/aethera/controlplane/20261222T030000Z-run12345.pgdump.aeb";
        var raw = Encoding.UTF8.GetBytes("synthetic-dump-data");
        string sha;
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var keyring = scope.ServiceProvider.GetRequiredService<MasterKeyring>();
            var key = BackupKeys.Current(keyring);
            using var enc = new MemoryStream();
            var sealedResult = await Aeb1Encryptor.EncryptAsync(new MemoryStream(raw), enc, key.Key, key.KeyId);
            sha = sealedResult.StoredSha256;
            fixture.Store.Uploaded[objectKey] = enc.ToArray();
            fixture.Store.LastModified[objectKey] = DateTimeOffset.UtcNow;

            var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
            db.BackupRuns.Add(new BackupRun
            {
                OrganizationId = t.Identity.OrganizationId,
                PolicyId = Guid.Parse(policyId),
                DestinationId = Guid.Parse(dest.Id()),
                Kind = BackupKind.ControlPlane,
                Trigger = BackupTrigger.Manual,
                Status = BackupRunStatus.Succeeded,
                Engine = "aethera",
                ObjectKey = objectKey,
                RawSizeBytes = raw.LongLength,
                StoredSizeBytes = sealedResult.StoredBytes,
                StoredSha256 = sha,
                KeyId = key.KeyId,
                FinishedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var accepted = await t.Admin.PostAsync("/api/v1/system/backup-policy/verify", new { });
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);

        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var verifier = scope.ServiceProvider.GetRequiredService<ControlPlaneBackupVerifier>();
            var outcome = await verifier.VerifyAsync(t.Identity.OrganizationId, null, null, default);
            Assert.Equal("succeeded", outcome.Status);
            Assert.Equal(raw.LongLength, outcome.RawSizeBytes);
            Assert.True(outcome.PgRestoreChecked);
            Assert.Equal(3, outcome.ArchiveEntries);
            Assert.Equal(raw, fixture.PgRestore.LastBytes);
        }
    }

    /// <summary>
    /// Two verifications at once, the first ones ever: both find no row. The one that saves second waits for the first one's transaction and then
    /// meets its row, which has to become an update instead of an error.
    /// </summary>
    [RequiresDatabaseFact]
    public async Task Two_first_saves_of_one_setting_at_once_both_succeed()
    {
        static LastVerifySetting Result(string status) => new(DateTimeOffset.UtcNow, status, null, null, null, null, false, null);
        await using var first = fixture.Factory.Services.CreateAsyncScope();
        await using var second = fixture.Factory.Services.CreateAsyncScope();
        var a = first.ServiceProvider.GetRequiredService<AetheraDbContext>();
        var b = second.ServiceProvider.GetRequiredService<AetheraDbContext>();
        await a.Settings.Where(x => x.Key == ResilienceStore.LastVerifyKey).ExecuteDeleteAsync();

        await using var transaction = await a.Database.BeginTransactionAsync();
        await ResilienceStore.SaveLastVerifyAsync(a, Result("first"), DateTimeOffset.UtcNow, default);
        var waiting = ResilienceStore.SaveLastVerifyAsync(b, Result("second"), DateTimeOffset.UtcNow, default);
        await Task.Delay(500);
        Assert.False(waiting.IsCompleted); // it did not see the first one's row, and waits for it
        await transaction.CommitAsync();
        await waiting;

        await using var third = fixture.Factory.Services.CreateAsyncScope();
        Assert.Contains("second", Assert.Single(await third.ServiceProvider.GetRequiredService<AetheraDbContext>().Settings.AsNoTracking().Where(x => x.Key == ResilienceStore.LastVerifyKey).ToListAsync()).ValueJson);
    }

    [RequiresDatabaseFact]
    public async Task AgentCertificateDetector_opens_warning_escalates_critical_and_resolves_on_renewal()
    {
        var t = await fixture.NewTenantAsync();
        var server = await t.CreateServerAsync();
        var serverId = Guid.Parse(server.Id());
        var key = AgentCertificateDetector.KeyOf(serverId);

        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
            var row = await db.Servers.FirstAsync(s => s.Id == serverId);
            row.Lifecycle = ServerLifecycle.Active;
            row.Transport = ServerTransport.Agent;
            row.CertExpiresAt = DateTimeOffset.UtcNow.AddDays(5);
            await db.SaveChangesAsync();

            var detector = scope.ServiceProvider.GetRequiredService<AgentCertificateDetector>();
            await detector.RunAsync(default);
            var warn = await db.Alerts.AsNoTracking().SingleAsync(a => a.OrganizationId == t.Identity.OrganizationId && a.DedupKey == key);
            Assert.Equal(AlertSeverity.Warning, warn.Severity);
            Assert.Equal(AlertState.Open, warn.State);

            row.CertExpiresAt = DateTimeOffset.UtcNow.AddDays(1);
            await db.SaveChangesAsync();
            await detector.RunAsync(default);
            var crit = await db.Alerts.AsNoTracking().SingleAsync(a => a.OrganizationId == t.Identity.OrganizationId && a.DedupKey == key);
            Assert.Equal(AlertSeverity.Critical, crit.Severity);

            row.CertExpiresAt = DateTimeOffset.UtcNow.AddDays(25);
            await db.SaveChangesAsync();
            await detector.RunAsync(default);
            var resolved = await db.Alerts.AsNoTracking().SingleAsync(a => a.OrganizationId == t.Identity.OrganizationId && a.DedupKey == key);
            Assert.Equal(AlertState.Resolved, resolved.State);
        }
    }
}
