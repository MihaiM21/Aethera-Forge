using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Json;
using Aethera.Api.Features.Auth;
using Aethera.Api.Http.Errors;
using Aethera.Api.Security;
using Aethera.Domain;
using Aethera.Infrastructure.Agents.Terminal;
using Aethera.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Aethera.Api.Features.Agents;

/// <summary>
/// The web terminal (ADR 0016): <c>GET /hubs/terminal/{workloadId}</c> upgraded to a WebSocket. Binary frames are terminal bytes in both
/// directions; text frames are JSON: the client sends <c>{"type":"resize","columns":80,"rows":24}</c>, the server sends
/// <c>{"type":"ready","container":…,"containers":[…]}</c> and, last, <c>{"type":"exit","code":0,"error":null}</c>.
/// <para>
/// It lives under <c>/hubs</c> so <see cref="HubOriginMiddleware"/> refuses a cookie-authenticated handshake from any other origin.
/// Administrators only (tokens: scope <c>admin</c>). Opening and closing are audited; what is typed or printed is never stored or logged.
/// </para>
/// </summary>
internal static class TerminalEndpoints
{
    private const int MaxInputMessage = 32 * 1024;
    private static readonly TimeSpan RecheckEvery = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Control(string? Type, int Columns, int Rows);

    public static void Map(IEndpointRouteBuilder root) =>
        root.MapGet("/hubs/terminal/{id:guid}", Connect)
            .RequireRole(AetheraPolicies.Admin)
            .RequireScope(Scopes.Admin)
            .ExcludeFromDescription();

    private static async Task<IResult> Connect(
        Guid id, HttpContext http, AetheraDbContext db, ICurrentActor actor, IAuditLog audit, IServiceProvider services, IClock clock,
        string? container, int? columns, int? rows, CancellationToken ct)
    {
        if (!http.WebSockets.IsWebSocketRequest) return ApiProblems.InvalidParameter("upgrade", "This endpoint is a WebSocket.", "websocket");

        var org = actor.OrganizationId ?? Guid.Empty;
        var workload = await db.Workloads.AsNoTracking()
            .Where(w => w.Id == id && w.Environment.Project.OrganizationId == org)
            .Select(w => new { w.Id, w.Name, w.ServerId, w.CurrentDeploymentId })
            .FirstOrDefaultAsync(ct);
        if (workload is null) return ApiProblems.NotFound("workload", id);

        var containers = workload.CurrentDeploymentId is { } current
            ? await db.Deployments.AsNoTracking().Where(d => d.Id == current).Select(d => d.ContainerIds).FirstOrDefaultAsync(ct) ?? []
            : [];
        // Only containers of this workload: the name in the query is a choice, never a target of its own.
        var target = string.IsNullOrEmpty(container) ? containers.FirstOrDefault() : containers.FirstOrDefault(c => c == container);
        if (!string.IsNullOrEmpty(container) && target is null) return ApiProblems.NotFound("container", container);

        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        if (target is null)
        {
            await ExitAsync(socket, -1, "This workload has no running container. Deploy it first.", ct);
            return Results.Empty;
        }

        var broker = services.GetService<TerminalBroker>();
        var userId = actor.UserId ?? Guid.Empty;
        var refusal = TerminalRefusal.AgentNotConnected;
        using var terminal = broker?.Open(workload.ServerId, userId, target, Side(columns, 80), Side(rows, 24), out refusal);
        if (terminal is null)
        {
            await ExitAsync(socket, -1, refusal switch
            {
                TerminalRefusal.AgentTooOld => "The server's agent does not offer terminals (update it, or enable them in its configuration).",
                TerminalRefusal.TooMany => $"You already have {TerminalBroker.MaxPerUser} terminals open. Close one first.",
                _ => "The server's agent is not connected.",
            }, ct);
            return Results.Empty;
        }

        var started = clock.UtcNow;
        var details = new { workload = workload.Name, container = target, serverId = workload.ServerId };
        await audit.RecordAsync("terminal.opened", "workload", workload.Id, details, ct);
        try
        {
            await SendTextAsync(socket, new { type = "ready", container = target, containers }, ct);
            await RelayAsync(socket, terminal, http.RequestServices.GetRequiredService<IServiceScopeFactory>(), http.User, ct);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            // The viewer left; disposing the session ends the process.
        }
        finally
        {
            terminal.Dispose();
            await audit.RecordAsync("terminal.closed", "workload", workload.Id,
                new { details.workload, details.container, details.serverId, seconds = (int)(clock.UtcNow - started).TotalSeconds }, CancellationToken.None);
        }

        return Results.Empty;
    }

    private static async Task RelayAsync(WebSocket socket, TerminalSession terminal, IServiceScopeFactory scopes, ClaimsPrincipal user, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var output = SendOutputAsync(socket, terminal, stop.Token);
        var input = ReceiveInputAsync(socket, terminal, stop.Token);
        var access = WatchAccessAsync(terminal, scopes, user, stop.Token);

        // Output ends after the exit frame; input ends when the viewer closes. Either way the session is over.
        var first = await Task.WhenAny(output, input);
        if (first == input)
        {
            terminal.Dispose();
            await Task.WhenAny(output, Task.Delay(TimeSpan.FromSeconds(2), ct));
        }

        await stop.CancelAsync();
        foreach (var task in new[] { output, input, access })
        {
            try
            {
                await task;
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
            {
                // Ending is what we wanted.
            }
        }
    }

    private static async Task SendOutputAsync(WebSocket socket, TerminalSession terminal, CancellationToken ct)
    {
        await foreach (var item in terminal.Events.ReadAllAsync(ct))
        {
            if (item.IsExit)
            {
                await ExitAsync(socket, item.ExitCode, item.Error, ct);
                return;
            }

            await socket.SendAsync(item.Data!, WebSocketMessageType.Binary, endOfMessage: true, ct);
            terminal.Ack(item.Data!.Length);
        }
    }

    private static async Task ReceiveInputAsync(WebSocket socket, TerminalSession terminal, CancellationToken ct)
    {
        var buffer = new byte[MaxInputMessage];
        var length = 0;
        while (socket.State is WebSocketState.Open or WebSocketState.CloseSent)
        {
            if (length == buffer.Length)
            {
                terminal.End("Closed: too much input at once.");
                return;
            }

            var result = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
            if (result.MessageType == WebSocketMessageType.Close) return;
            length += result.Count;
            if (!result.EndOfMessage) continue;

            if (result.MessageType == WebSocketMessageType.Binary) terminal.Input(buffer.AsSpan(0, length));
            else if (TryRead(buffer.AsSpan(0, length)) is { Type: "resize" } resize) terminal.Resize(Side(resize.Columns, 80), Side(resize.Rows, 24));
            length = 0;
        }
    }

    private static Control? TryRead(ReadOnlySpan<byte> text)
    {
        try
        {
            return JsonSerializer.Deserialize<Control>(text, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A terminal outlives the request that was authorized: signing out, revoking a token or losing the role ends it.</summary>
    private static async Task WatchAccessAsync(TerminalSession terminal, IServiceScopeFactory scopes, ClaimsPrincipal user, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(RecheckEvery);
        while (await timer.WaitForNextTickAsync(ct))
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AetheraDbContext>();
            var now = scope.ServiceProvider.GetRequiredService<IClock>().UtcNow;
            if (await TerminalAccess.StillAllowedAsync(db, user, now, ct)) continue;
            terminal.End("Closed: you no longer have access.");
            return;
        }
    }

    private static Task SendTextAsync(WebSocket socket, object value, CancellationToken ct) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value, Json), WebSocketMessageType.Text, endOfMessage: true, ct);

    private static async Task ExitAsync(WebSocket socket, int code, string? error, CancellationToken ct)
    {
        if (socket.State != WebSocketState.Open) return;
        await SendTextAsync(socket, new { type = "exit", code, error }, ct);
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ended", ct);
    }

    private static uint Side(int? value, int fallback) => (uint)(value is > 0 and <= 1000 ? value.Value : fallback);
}

/// <summary>Whether the caller who opened a terminal could still open it now.</summary>
public static class TerminalAccess
{
    public static async Task<bool> StillAllowedAsync(AetheraDbContext db, ClaimsPrincipal user, DateTimeOffset now, CancellationToken ct)
    {
        var userId = AetheraPrincipal.ReadGuid(user, AetheraClaimTypes.UserId);
        var org = AetheraPrincipal.ReadGuid(user, AetheraClaimTypes.OrganizationId);
        var role = await (from u in db.Users
                          join m in db.OrganizationMembers on u.Id equals m.UserId
                          where u.Id == userId && u.IsActive && m.OrganizationId == org
                          select (OrganizationRole?)m.Role).FirstOrDefaultAsync(ct);
        if (role is null || role < OrganizationRole.Admin) return false;

        if (AuthClaims.ReadSessionId(user) is { } session)
            return await db.UserSessions.AnyAsync(s => s.Id == session && s.RevokedAt == null && s.ExpiresAt > now, ct);
        return AetheraPrincipal.ReadGuid(user, AetheraClaimTypes.TokenId) is { } token
               && await db.ApiTokens.AnyAsync(t => t.Id == token && t.RevokedAt == null && (t.ExpiresAt == null || t.ExpiresAt > now), ct);
    }
}
