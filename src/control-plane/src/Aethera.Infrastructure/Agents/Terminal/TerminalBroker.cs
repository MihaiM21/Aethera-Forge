using System.Collections.Concurrent;
using System.Threading.Channels;
using Aethera.Infrastructure.Agents.Sessions;
using Google.Protobuf;
using P = Aethera.Agent.V1;

namespace Aethera.Infrastructure.Agents.Terminal;

/// <summary>What a terminal session tells its viewer: output bytes, or that it ended.</summary>
public sealed record TerminalEvent(byte[]? Data, int ExitCode = 0, string? Error = null)
{
    public bool IsExit => Data is null;
}

/// <summary>Why a terminal could not be opened.</summary>
public enum TerminalRefusal
{
    None,
    AgentNotConnected,
    AgentTooOld,
    TooMany,
}

/// <summary>
/// Joins the people watching terminals to the agents running them (ADR 0016). Sessions live in memory, like agent sessions: one belongs to
/// the agent stream it was opened on, so only that stream can write to it, and it ends with the stream.
/// </summary>
public sealed class TerminalBroker(AgentSessionRegistry registry)
{
    public const string Capability = "terminal.v1";

    /// <summary>Open terminals per user, across servers.</summary>
    public const int MaxPerUser = 5;

    /// <summary>Output the agent may have sent that the viewer has not taken. The agent stops at 256 KiB; past this it is misbehaving.</summary>
    private const int MaxBufferedBytes = 1 << 20;

    private readonly ConcurrentDictionary<string, TerminalSession> _open = new(StringComparer.Ordinal);
    private readonly Lock _admit = new();

    public TerminalSession? Open(Guid serverId, Guid userId, string container, uint columns, uint rows, out TerminalRefusal refusal)
    {
        var agent = registry.Session(serverId);
        if (agent is not { IsClosed: false })
        {
            refusal = TerminalRefusal.AgentNotConnected;
            return null;
        }

        if (!agent.Capabilities.Contains(Capability))
        {
            refusal = TerminalRefusal.AgentTooOld;
            return null;
        }

        TerminalSession session;
        lock (_admit)
        {
            if (_open.Values.Count(s => s.UserId == userId) >= MaxPerUser)
            {
                refusal = TerminalRefusal.TooMany;
                return null;
            }

            session = new TerminalSession(this, agent, userId);
            _open[session.Id] = session;
        }

        if (!agent.Send(new P.ControlMessage { TerminalOpen = new P.TerminalOpen { SessionId = session.Id, Container = container, Columns = columns, Rows = rows } }))
        {
            _open.TryRemove(session.Id, out _);
            refusal = TerminalRefusal.AgentNotConnected;
            return null;
        }

        refusal = TerminalRefusal.None;
        return session;
    }

    internal void OnOutput(AgentSession from, P.TerminalOutput output)
    {
        if (!_open.TryGetValue(output.SessionId, out var session) || session.Agent != from) return;
        if (!session.TryBuffer(output.Data.Length, MaxBufferedBytes)) End(session, "Closed: the server sent more than it was allowed to.", tellAgent: true);
        else session.Publish(new TerminalEvent(output.Data.ToByteArray()));
    }

    internal void OnExit(AgentSession from, P.TerminalExit exit)
    {
        if (!_open.TryGetValue(exit.SessionId, out var session) || session.Agent != from) return;
        if (!_open.TryRemove(exit.SessionId, out _)) return;
        session.Finish(new TerminalEvent(null, exit.ExitCode, string.IsNullOrEmpty(exit.Error) ? null : exit.Error));
    }

    /// <summary>The agent stream is gone, so are its terminals.</summary>
    internal void SessionEnded(AgentSession from)
    {
        foreach (var session in _open.Values.Where(s => s.Agent == from).ToList()) End(session, "The server's agent disconnected.", tellAgent: false);
    }

    internal void End(TerminalSession session, string? error, bool tellAgent)
    {
        if (!_open.TryRemove(session.Id, out _)) return;
        if (tellAgent) session.Agent.Send(new P.ControlMessage { TerminalClose = new P.TerminalClose { SessionId = session.Id } });
        session.Finish(new TerminalEvent(null, -1, error));
    }
}

/// <summary>One open terminal, as its viewer sees it. Disposing it ends the process on the server.</summary>
public sealed class TerminalSession : IDisposable
{
    private readonly TerminalBroker _broker;
    private readonly Channel<TerminalEvent> _events = Channel.CreateUnbounded<TerminalEvent>(new UnboundedChannelOptions { SingleReader = true });
    private int _buffered;

    internal TerminalSession(TerminalBroker broker, AgentSession agent, Guid userId)
    {
        _broker = broker;
        Agent = agent;
        UserId = userId;
    }

    public string Id { get; } = Guid.CreateVersion7().ToString("N");

    public Guid UserId { get; }

    internal AgentSession Agent { get; }

    public ChannelReader<TerminalEvent> Events => _events.Reader;

    public void Input(ReadOnlySpan<byte> data) =>
        Agent.Send(new P.ControlMessage { TerminalInput = new P.TerminalInput { SessionId = Id, Data = ByteString.CopyFrom(data) } });

    public void Resize(uint columns, uint rows) =>
        Agent.Send(new P.ControlMessage { TerminalResize = new P.TerminalResize { SessionId = Id, Columns = columns, Rows = rows } });

    /// <summary>The viewer took this many output bytes: the agent may send that much more.</summary>
    public void Ack(int bytes)
    {
        Interlocked.Add(ref _buffered, -bytes);
        Agent.Send(new P.ControlMessage { TerminalAck = new P.TerminalAck { SessionId = Id, Bytes = (uint)bytes } });
    }

    /// <summary>Ends the session with a reason the viewer sees.</summary>
    public void End(string reason) => _broker.End(this, reason, tellAgent: true);

    public void Dispose() => _broker.End(this, null, tellAgent: true);

    internal bool TryBuffer(int bytes, int limit) => Interlocked.Add(ref _buffered, bytes) <= limit;

    internal void Publish(TerminalEvent item) => _events.Writer.TryWrite(item);

    internal void Finish(TerminalEvent exit)
    {
        _events.Writer.TryWrite(exit);
        _events.Writer.TryComplete();
    }
}
