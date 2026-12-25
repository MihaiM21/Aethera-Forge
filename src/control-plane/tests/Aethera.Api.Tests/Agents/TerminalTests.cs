using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using Aethera.Agent.V1;
using Aethera.Api.Features.Agents;
using Aethera.Api.Features.Auth;
using Aethera.Api.Security;
using Aethera.Api.Tests.Resources;
using Aethera.Domain;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Aethera.Api.Tests.Agents;

/// <summary>The web terminal (ADR 0016): a browser WebSocket on one side, a scripted agent on the other.</summary>
[Collection(AgentsApiCollection.Name)]
public sealed class TerminalTests(AgentsApiFixture fixture)
{
    private sealed record Target(Tenant Tenant, Guid ServerId, Guid WorkloadId);

    private async Task<Target> NewTargetAsync()
    {
        var tenant = await fixture.NewTenantAsync();
        var server = await tenant.CreateServerAsync();
        var (_, environmentId) = await tenant.CreateProjectWithEnvironmentAsync();
        var application = await tenant.CreateApplicationAsync(environmentId, server.Id());
        var workloadId = Guid.Parse(application.Id());

        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
        var workload = await db.Workloads.SingleAsync(w => w.Id == workloadId);
        var deployment = Deployment.Queue(workload.Id, workload.EnvironmentId, workload.ServerId, workload.AllocateDeploymentNumber(),
            DeploymentTrigger.Manual, DateTimeOffset.UtcNow, DeploymentStrategies.LowDowntime);
        deployment.ContainerIds = ["web-1", "web-2"];
        db.Add(deployment);
        workload.CurrentDeploymentId = deployment.Id;
        await db.SaveChangesAsync();
        return new(tenant, workload.ServerId, workloadId);
    }

    private async Task<FakeAgent> AgentAsync(Guid serverId, bool terminals = true)
    {
        var agent = FakeAgent.Start(fixture.Factory.Services, serverId, hello =>
        {
            if (terminals) hello.Capabilities.Add("terminal.v1");
        });
        await agent.ExpectWelcomeAsync();
        return agent;
    }

    private Task<WebSocket> ConnectAsync(HttpClient caller, Guid workloadId, string query = "", string origin = "http://localhost")
    {
        var client = fixture.Factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            foreach (var header in caller.DefaultRequestHeaders) request.Headers[header.Key] = header.Value.ToArray();
            request.Headers.Origin = origin;
        };
        return client.ConnectAsync(new Uri($"ws://localhost/hubs/terminal/{workloadId}{query}"), CancellationToken.None);
    }

    private static async Task<(WebSocketMessageType Type, string Text)> ReceiveAsync(WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[64 * 1024];
        var result = await socket.ReceiveAsync(buffer.AsMemory(), timeout.Token);
        return (result.MessageType, Encoding.UTF8.GetString(buffer, 0, result.Count));
    }

    private static async Task<JsonNode> ReceiveControlAsync(WebSocket socket)
    {
        var (type, text) = await ReceiveAsync(socket);
        Assert.Equal(WebSocketMessageType.Text, type);
        return JsonNode.Parse(text)!;
    }

    private static Task SendAsync(WebSocket socket, string text, WebSocketMessageType type) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), type, endOfMessage: true, CancellationToken.None);

    private static AgentMessage Output(string sessionId, string text) =>
        new() { TerminalOutput = new TerminalOutput { SessionId = sessionId, Data = Google.Protobuf.ByteString.CopyFromUtf8(text) } };

    [RequiresDatabaseFact]
    public async Task An_administrator_types_into_the_container_and_reads_what_it_prints()
    {
        var target = await NewTargetAsync();
        await using var agent = await AgentAsync(target.ServerId);
        var other = await NewTargetAsync();
        await using var stranger = await AgentAsync(other.ServerId);

        using var socket = await ConnectAsync(target.Tenant.Admin, target.WorkloadId, "?columns=100&rows=30");
        var open = await agent.NextAsync(m => m.TerminalOpen);
        Assert.Equal(("web-1", 100u, 30u), (open.Container, open.Columns, open.Rows));
        var ready = await ReceiveControlAsync(socket);
        Assert.Equal("ready", ready["type"]!.GetValue<string>());
        Assert.Equal(2, ready["containers"]!.AsArray().Count);

        // Only the stream that runs the session may write to it.
        stranger.Send(Output(open.SessionId, "forged"));
        await Task.Delay(100);
        agent.Send(Output(open.SessionId, "$ "));
        Assert.Equal((WebSocketMessageType.Binary, "$ "), await ReceiveAsync(socket));
        var ack = await agent.NextAsync(m => m.TerminalAck);
        Assert.Equal(2u, ack.Bytes);

        await SendAsync(socket, "cat /etc/hostname\n", WebSocketMessageType.Binary);
        Assert.Equal("cat /etc/hostname\n", (await agent.NextAsync(m => m.TerminalInput)).Data.ToStringUtf8());
        await SendAsync(socket, """{"type":"resize","columns":120,"rows":40}""", WebSocketMessageType.Text);
        var resize = await agent.NextAsync(m => m.TerminalResize);
        Assert.Equal((120u, 40u), (resize.Columns, resize.Rows));

        agent.Send(new AgentMessage { TerminalExit = new TerminalExit { SessionId = open.SessionId, ExitCode = 3 } });
        var exit = await ReceiveControlAsync(socket);
        Assert.Equal(3, exit["code"]!.GetValue<int>());
        Assert.Null(exit["error"]);
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);

        await GatewayFixture.EventuallyAsync(
            async () => (await target.Tenant.AuditAsync(target.WorkloadId.ToString(), "terminal.closed")).Count == 1, "the closing audit row");
        var rows = await target.Tenant.AuditAsync(target.WorkloadId.ToString());
        var opened = Assert.Single(rows, r => r.Action == "terminal.opened");
        Assert.Contains("web-1", opened.MetadataJson);
        Assert.DoesNotContain(rows, r => r.MetadataJson.Contains("hostname", StringComparison.Ordinal));
    }

    [RequiresDatabaseFact]
    public async Task Leaving_ends_the_process_and_losing_the_agent_ends_the_view()
    {
        var target = await NewTargetAsync();
        await using var agent = await AgentAsync(target.ServerId);

        using (var socket = await ConnectAsync(target.Tenant.Admin, target.WorkloadId, "?container=web-2"))
        {
            var open = await agent.NextAsync(m => m.TerminalOpen);
            Assert.Equal("web-2", open.Container);
            await ReceiveControlAsync(socket);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
            Assert.Equal(open.SessionId, (await agent.NextAsync(m => m.TerminalClose)).SessionId);
        }

        using var second = await ConnectAsync(target.Tenant.Admin, target.WorkloadId);
        await agent.NextAsync(m => m.TerminalOpen);
        await ReceiveControlAsync(second);
        agent.Drop();
        var exit = await ReceiveControlAsync(second);
        Assert.Contains("disconnected", exit["error"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [RequiresDatabaseFact]
    public async Task A_server_without_a_capable_agent_says_why()
    {
        var target = await NewTargetAsync();
        using (var socket = await ConnectAsync(target.Tenant.Admin, target.WorkloadId))
            Assert.Contains("not connected", (await ReceiveControlAsync(socket))["error"]!.GetValue<string>(), StringComparison.Ordinal);

        await using var agent = await AgentAsync(target.ServerId, terminals: false);
        using var second = await ConnectAsync(target.Tenant.Admin, target.WorkloadId);
        Assert.Contains("does not offer terminals", (await ReceiveControlAsync(second))["error"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.DoesNotContain(await agent.DrainAsync(), m => m.PayloadCase == ControlMessage.PayloadOneofCase.TerminalOpen);
    }

    [RequiresDatabaseFact]
    public async Task Only_administrators_of_the_organization_from_our_own_origin_get_in()
    {
        var target = await NewTargetAsync();
        var outsider = await fixture.NewTenantAsync();

        async Task RefusedAsync(HttpClient caller, int status, string query = "", string origin = "http://localhost")
        {
            var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => ConnectAsync(caller, target.WorkloadId, query, origin));
            Assert.Contains(status.ToString(System.Globalization.CultureInfo.InvariantCulture), error.Message, StringComparison.Ordinal);
        }

        await RefusedAsync(target.Tenant.Developer, 403);
        await RefusedAsync(target.Tenant.Token(OrganizationRole.Admin, "read", "write", "deploy"), 403);
        await RefusedAsync(outsider.Owner, 404);
        await RefusedAsync(target.Tenant.Admin, 404, "?container=aethera-traefik");
        await RefusedAsync(target.Tenant.Admin, 403, origin: "http://app.localhost");
    }

    [RequiresDatabaseFact]
    public async Task An_open_terminal_stops_being_allowed_when_the_session_or_the_role_goes()
    {
        var tenant = await fixture.NewTenantAsync();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
        var now = DateTimeOffset.UtcNow;
        var userId = tenant.Identity.UserId;
        var session = new UserSession
        {
            UserId = userId, SecretHash = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), CreatedAt = now, UpdatedAt = now, LastSeenAt = now, ExpiresAt = now.AddHours(1),
        };
        db.UserSessions.Add(session);
        await db.SaveChangesAsync();

        var principal = AetheraPrincipal.Create(AetheraAuthSchemes.Session, userId, tenant.Identity.OrganizationId, OrganizationRole.Owner);
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(AuthClaims.SessionId, session.Id.ToString()));
        Assert.True(await TerminalAccess.StillAllowedAsync(db, principal, now, CancellationToken.None));
        Assert.False(await TerminalAccess.StillAllowedAsync(db, principal, now.AddHours(2), CancellationToken.None));

        session.Revoke(now);
        await db.SaveChangesAsync();
        Assert.False(await TerminalAccess.StillAllowedAsync(db, principal, now, CancellationToken.None));

        await db.UserSessions.Where(s => s.Id == session.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, (DateTimeOffset?)null));
        await db.OrganizationMembers.Where(m => m.UserId == userId).ExecuteUpdateAsync(s => s.SetProperty(m => m.Role, OrganizationRole.Developer));
        Assert.False(await TerminalAccess.StillAllowedAsync(db, principal, now, CancellationToken.None));
    }
}
