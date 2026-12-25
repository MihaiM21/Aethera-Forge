using Aethera.Api.Features.Audit;
using Aethera.Api;
using Aethera.Api.Features.Agents;
using Aethera.Api.Features.Auth;
using Aethera.Api.Features.Backups;
using Aethera.Api.Features.Deployments;
using Aethera.Api.Features.DnsProviders;
using Aethera.Api.Features.Jobs;
using Aethera.Api.Features.Mesh;
using Aethera.Api.Features.Notifications;
using Aethera.Api.Features.Placement;
using Aethera.Api.Features.Previews;
using Aethera.Api.Features.Resources;
using Aethera.Api.Features.ScheduledTasks;
using Aethera.Api.Features.SystemOps;
using Aethera.Api.Http;
using Aethera.Api.OpenApi;
using Aethera.Api.Web;
using Aethera.Infrastructure.Persistence;
using Aethera.Infrastructure.SelfOps;

// Host tools that run instead of the web application (`aethera backup-decrypt`, `aethera reset-password`, `aethera reset-2fa` run them inside the container).
if (args is [BackupDecryptCommand.Name, ..])
    return await BackupDecryptCommand.RunAsync(args[1..], Console.Error);
if (args is [Aethera.Api.HostCommands.RecoveryKitDecryptCommand.Name, ..])
    return await Aethera.Api.HostCommands.RecoveryKitDecryptCommand.RunAsync(args[1..], Console.In, Console.Error);
if (args is [Aethera.Api.HostCommands.BackupDownloadCommand.Name, ..])
    return await Aethera.Api.HostCommands.BackupDownloadCommand.RunAsync(args[1..], Console.Error);
if (args is [Aethera.Api.HostCommands.BackupVerifyCommand.Name, ..])
    return await Aethera.Api.HostCommands.BackupVerifyCommand.RunAsync(args[1..], Console.Error);
if (await Aethera.Api.HostCommands.ResetPasswordCommand.TryRunAsync(args, Console.In, Console.Out, Console.Error) is { } hostCommandExit)
    return hostCommandExit;
if (await Aethera.Api.HostCommands.ResetTwoFactorCommand.TryRunAsync(args, Console.Error) is { } resetTwoFactorExit)
    return resetTwoFactorExit;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAetheraPersistence(builder.Configuration);
builder.Services.AddAetheraApi(builder.Configuration); // WP1.0: JSON, errors, security, CORS, OpenAPI, validation, clock, audit
builder.Services.AddAuth(builder.Configuration);       // WP1.1
builder.Services.AddResources(builder.Configuration);  // WP1.2
builder.Services.AddJobs(builder.Configuration);       // WP1.3
builder.Services.AddAgentGateway(builder.Configuration); // WP2.2: internal CA, mTLS gRPC gateway, agent transport
builder.Services.AddDeployments(builder.Configuration);  // WP3.2: deployment engine, strategies, deploy/lifecycle jobs
builder.Services.AddSelfOps(builder.Configuration);      // WP5.2: update checks, updater channel, scheduled maintenance
builder.Services.AddNotifications(builder.Configuration);  // R1.2: email, channels, alerts (INotifier)
builder.Services.AddBackups(builder.Configuration);        // R1.1: destinations, policies, runs, restores
builder.Services.AddScheduledTasks(builder.Configuration); // R1.3: tasks run inside workload containers
builder.Services.AddDns(builder.Configuration);            // R1.5: DNS providers (Cloudflare) and the DNS check
builder.Services.AddPlacement(builder.Configuration);      // R2.1: placement, capacity, build elsewhere
builder.Services.AddMesh(builder.Configuration);           // R2.2: WireGuard / Tailscale mesh
builder.Services.AddPreviews(builder.Configuration);       // R2.3: pull request previews

var app = builder.Build();

// Opt-in: containers/dev set Aethera:Database:AutoMigrate=true; production upgrades are explicit (WP5.2).
// Not reached by the build-time OpenAPI generator, which stops the host after Build().
await app.Services.MigrateAetheraDatabaseIfEnabledAsync(app.Configuration);

app.UseAgentGateway();    // WP2.2: keeps the gRPC port and the API ports apart
app.UseAetheraApi();
app.MapOperationalEndpoints(); // /health, /ready
app.MapAetheraDocs();          // /api/openapi/{documentName}.json, /api/docs

var api = app.MapApiGroup();   // /api/v1, authenticated by default
api.MapAuth();                 // WP1.1
api.MapResources();            // WP1.2
api.MapJobs();                 // WP1.3
api.MapAgents();               // WP2.2
api.MapDeployments();          // WP3.2-3.4: deployments, rollback, build detection, proxy, webhook management
api.MapAuditLog();             // WP4.4: audit log viewer
api.MapSystem();               // WP5.2: version, updates, maintenance, agent update
api.MapNotifications();        // R1.2
api.MapBackups();              // R1.1
api.MapScheduledTasks();       // R1.3
api.MapDns();                  // R1.5: DNS providers
api.MapPlacement();            // R2.1
api.MapMesh();                 // R2.2
api.MapPreviews();             // R2.3
api.MapContributors();         // test/extension seam
app.MapGitWebhooks();          // WP3.4: POST /webhooks/git/{endpointId} (anonymous, signature-verified)
app.MapJobsHubs();             // WP1.3: /hubs/* (SignalR) at the root
app.MapAgentGateway();         // WP2.2: AgentService + EnrollmentService (gRPC, mTLS listener only)
app.MapTerminals();            // ADR 0016: the web terminal, GET /hubs/terminal/{workloadId}
app.UseAetheraStaticWeb();     // ADR 0005: the Next.js export, for every path no endpoint claimed

app.Run();
return 0;

// Exposed so integration tests can use WebApplicationFactory<Program>.
public partial class Program;
