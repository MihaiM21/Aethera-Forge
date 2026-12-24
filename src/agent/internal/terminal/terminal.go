// Package terminal serves interactive shells in workload containers (ADR 0016).
//
// A session is opened by the control plane for one container. The agent checks
// the container with the same policy as container_exec, chooses the shell
// itself, relays bytes both ways with a byte window for flow control, and ends
// the session when it is idle too long, too old, or the control plane stream is
// gone.
package terminal

import (
	"context"
	"errors"
	"log/slog"
	"sync"
	"time"

	agentv1 "github.com/mihaim21/aethera-forge/agent/gen/aethera/agent/v1"
	"github.com/mihaim21/aethera-forge/agent/internal/docker"
	"github.com/mihaim21/aethera-forge/agent/internal/policy"
)

// Capability is advertised when terminals are served.
const Capability = "terminal.v1"

const (
	MaxSessions = 5
	// Window is how much output may be on its way before the agent stops reading.
	Window      = 256 << 10
	chunkSize   = 8 << 10
	maxInput    = 64 << 10
	maxSide     = 1000
	idleTimeout = 15 * time.Minute
	maxLifetime = 4 * time.Hour
)

// shell prefers bash and falls back to sh. The control plane sends no command.
var shell = []string{"/bin/sh", "-c", "if command -v bash >/dev/null 2>&1; then exec bash; else exec sh; fi"}

// Manager owns the sessions. Its methods never block the control plane stream
// for long: opening and relaying happen on their own goroutines.
type Manager struct {
	Docker docker.API
	Policy *policy.Policy
	// Send queues a message for the control plane; false means "not now".
	Send func(*agentv1.AgentMessage) bool
	Log  *slog.Logger
	// Zero means the defaults above (tests shorten them).
	IdleTimeout, MaxLifetime time.Duration

	mu       sync.Mutex
	sessions map[string]*session
}

type session struct {
	id     string
	cancel context.CancelFunc
	input  chan []byte
	resize chan [2]uint

	mu      sync.Mutex
	unacked int
	acked   chan struct{}
	active  time.Time
}

func (s *session) touch() {
	s.mu.Lock()
	s.active = time.Now()
	s.mu.Unlock()
}

func (s *session) idle() time.Duration {
	s.mu.Lock()
	defer s.mu.Unlock()
	return time.Since(s.active)
}

// Open starts a session, or reports right away why it cannot.
func (m *Manager) Open(ctx context.Context, req *agentv1.TerminalOpen) {
	id := req.GetSessionId()
	if id == "" || len(id) > 64 {
		return
	}
	lifetime := m.MaxLifetime
	if lifetime <= 0 {
		lifetime = maxLifetime
	}
	ctx, cancel := context.WithTimeout(ctx, lifetime)
	s := &session{id: id, cancel: cancel, input: make(chan []byte, 64), resize: make(chan [2]uint, 4), acked: make(chan struct{}, 1), active: time.Now()}

	m.mu.Lock()
	if m.sessions == nil {
		m.sessions = map[string]*session{}
	}
	_, duplicate := m.sessions[id]
	full := len(m.sessions) >= MaxSessions
	if !duplicate && !full {
		m.sessions[id] = s
	}
	m.mu.Unlock()
	switch {
	case duplicate:
		cancel()
	case full:
		cancel()
		go m.exit(context.Background(), id, -1, "Too many terminals are open on this server.")
	default:
		go m.run(ctx, s, req)
	}
}

func (m *Manager) run(ctx context.Context, s *session, req *agentv1.TerminalOpen) {
	defer func() {
		s.cancel()
		m.mu.Lock()
		delete(m.sessions, s.id)
		m.mu.Unlock()
	}()

	term, err := m.start(ctx, req)
	if err != nil {
		m.exit(context.Background(), s.id, -1, err.Error())
		return
	}
	var once sync.Once
	closeTerm := func() { once.Do(func() { _ = term.Close() }) }
	defer closeTerm()

	idle := m.IdleTimeout
	if idle <= 0 {
		idle = idleTimeout
	}
	reason := make(chan string, 1)
	done := make(chan struct{})
	// Writing and ending are separate: a program that does not read its input
	// blocks Write, and only closing the terminal releases it.
	go func() {
		for {
			select {
			case <-done:
				return
			case data := <-s.input:
				s.touch()
				if _, err := term.Write(data); err != nil {
					closeTerm()
				}
			case size := <-s.resize:
				_ = term.Resize(ctx, size[0], size[1])
			}
		}
	}()
	go func() {
		tick := time.NewTicker(min(idle, 10*time.Second))
		defer tick.Stop()
		for {
			select {
			case <-done:
				return
			case <-tick.C:
				if s.idle() >= idle {
					reason <- "Closed after being idle."
					closeTerm()
					return
				}
			case <-ctx.Done():
				reason <- ended(ctx.Err())
				closeTerm()
				return
			}
		}
	}()

	m.relay(ctx, s, term)
	close(done)

	message, code := "", -1
	select {
	case message = <-reason:
	default:
		if err := ctx.Err(); err != nil {
			message = ended(err)
		} else {
			code = term.ExitCode(context.Background())
		}
	}
	m.exit(context.Background(), s.id, code, message)
}

func ended(err error) string {
	if errors.Is(err, context.DeadlineExceeded) {
		return "Closed: the session reached its maximum length."
	}
	return "Closed."
}

func (m *Manager) start(ctx context.Context, req *agentv1.TerminalOpen) (docker.Terminal, error) {
	info, err := m.Docker.ContainerInspect(ctx, req.GetContainer(), false)
	if err != nil {
		return nil, errors.New("the container was not found")
	}
	if info.GetState() != agentv1.ContainerState_CONTAINER_STATE_RUNNING {
		return nil, errors.New("the container is not running")
	}
	if err := m.Policy.CheckExecTarget(info); err != nil {
		return nil, err
	}
	// By id from here on: a name could be re-pointed.
	term, err := m.Docker.ContainerTerminal(ctx, docker.TerminalSpec{
		Container: info.GetId(), Argv: shell, Env: []string{"TERM=xterm-256color"},
		Columns: side(req.GetColumns(), 80), Rows: side(req.GetRows(), 24),
	})
	if err != nil {
		m.logger().Warn("terminal could not start", "container", req.GetContainer(), "error", err.Error())
		return nil, errors.New("a shell could not be started in this container")
	}
	return term, nil
}

// relay sends output until the terminal ends, never more than Window ahead of the person.
func (m *Manager) relay(ctx context.Context, s *session, term docker.Terminal) {
	buf := make([]byte, chunkSize)
	for {
		n, err := term.Read(buf)
		if n > 0 {
			data := append([]byte(nil), buf[:n]...)
			s.mu.Lock()
			s.unacked += n
			s.mu.Unlock()
			if !m.send(ctx, &agentv1.AgentMessage{Payload: &agentv1.AgentMessage_TerminalOutput{
				TerminalOutput: &agentv1.TerminalOutput{SessionId: s.id, Data: data},
			}}) {
				return
			}
			for {
				s.mu.Lock()
				over := s.unacked >= Window
				s.mu.Unlock()
				if !over {
					break
				}
				select {
				case <-s.acked:
				case <-ctx.Done():
					return
				}
			}
		}
		if err != nil {
			return
		}
	}
}

// send retries until the queue takes the message or ctx ends: terminal bytes
// must not be dropped, and the exit must not overtake them (same queue).
func (m *Manager) send(ctx context.Context, msg *agentv1.AgentMessage) bool {
	for !m.Send(msg) {
		select {
		case <-ctx.Done():
			return false
		case <-time.After(50 * time.Millisecond):
		}
	}
	return true
}

func (m *Manager) exit(ctx context.Context, id string, code int, message string) {
	ctx, cancel := context.WithTimeout(ctx, 5*time.Second)
	defer cancel()
	m.send(ctx, &agentv1.AgentMessage{Payload: &agentv1.AgentMessage_TerminalExit{
		TerminalExit: &agentv1.TerminalExit{SessionId: id, ExitCode: int32(code), Error: message},
	}})
}

// Input passes keystrokes on. A session that does not take them is closed.
func (m *Manager) Input(req *agentv1.TerminalInput) {
	s := m.find(req.GetSessionId())
	if s == nil || len(req.GetData()) > maxInput {
		return
	}
	select {
	case s.input <- req.GetData():
	default:
		s.cancel()
	}
}

// Resize changes the window size.
func (m *Manager) Resize(req *agentv1.TerminalResize) {
	if s := m.find(req.GetSessionId()); s != nil {
		select {
		case s.resize <- [2]uint{side(req.GetColumns(), 80), side(req.GetRows(), 24)}:
		default:
		}
	}
}

// Ack frees room in the output window.
func (m *Manager) Ack(req *agentv1.TerminalAck) {
	s := m.find(req.GetSessionId())
	if s == nil {
		return
	}
	s.mu.Lock()
	s.unacked = max(0, s.unacked-int(req.GetBytes()))
	s.mu.Unlock()
	select {
	case s.acked <- struct{}{}:
	default:
	}
}

// Close ends one session.
func (m *Manager) Close(id string) {
	if s := m.find(id); s != nil {
		s.cancel()
	}
}

// CloseAll ends every session (the control plane stream is gone).
func (m *Manager) CloseAll() {
	m.mu.Lock()
	defer m.mu.Unlock()
	for _, s := range m.sessions {
		s.cancel()
	}
}

// Count is the number of open sessions.
func (m *Manager) Count() int {
	m.mu.Lock()
	defer m.mu.Unlock()
	return len(m.sessions)
}

func (m *Manager) find(id string) *session {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.sessions[id]
}

func (m *Manager) logger() *slog.Logger {
	if m.Log != nil {
		return m.Log
	}
	return slog.Default()
}

func side(v uint32, fallback uint) uint {
	if v == 0 || v > maxSide {
		return fallback
	}
	return uint(v)
}
