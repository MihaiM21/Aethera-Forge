package terminal

import (
	"context"
	"strings"
	"sync"
	"testing"
	"time"

	agentv1 "github.com/mihaim21/aethera-forge/agent/gen/aethera/agent/v1"
	"github.com/mihaim21/aethera-forge/agent/internal/config"
	"github.com/mihaim21/aethera-forge/agent/internal/docker"
	"github.com/mihaim21/aethera-forge/agent/internal/docker/dockertest"
	"github.com/mihaim21/aethera-forge/agent/internal/policy"
)

type messages struct {
	mu  sync.Mutex
	all []*agentv1.AgentMessage
}

func (m *messages) send(msg *agentv1.AgentMessage) bool {
	m.mu.Lock()
	defer m.mu.Unlock()
	m.all = append(m.all, msg)
	return true
}

func (m *messages) output() string {
	m.mu.Lock()
	defer m.mu.Unlock()
	var b strings.Builder
	for _, msg := range m.all {
		b.Write(msg.GetTerminalOutput().GetData())
	}
	return b.String()
}

func (m *messages) exit() *agentv1.TerminalExit {
	m.mu.Lock()
	defer m.mu.Unlock()
	for _, msg := range m.all {
		if e := msg.GetTerminalExit(); e != nil {
			return e
		}
	}
	return nil
}

func eventually(t *testing.T, ok func() bool, what string) {
	t.Helper()
	for deadline := time.Now().Add(3 * time.Second); !ok(); time.Sleep(5 * time.Millisecond) {
		if time.Now().After(deadline) {
			t.Fatalf("timed out waiting for %s", what)
		}
	}
}

func setup(t *testing.T, labels map[string]string) (*Manager, *dockertest.Fake, *messages) {
	t.Helper()
	fake := dockertest.New()
	fake.AddContainer(&agentv1.ContainerInfo{Id: "abc123", Name: "web", State: agentv1.ContainerState_CONTAINER_STATE_RUNNING, Labels: labels})
	out := &messages{}
	pol := policy.New(config.Default())
	pol.SetSelfContainer()
	return &Manager{Docker: fake, Policy: pol, Send: out.send}, fake, out
}

var managed = map[string]string{policy.LabelManaged: "true", policy.LabelWorkload: "w1"}

func TestSessionRelaysBothWaysAndReportsTheExit(t *testing.T) {
	m, fake, out := setup(t, managed)
	m.Open(context.Background(), &agentv1.TerminalOpen{SessionId: "s1", Container: "web", Columns: 100, Rows: 30})
	eventually(t, func() bool { return fake.Terminal() != nil }, "the terminal")
	term := fake.Terminal()

	term.Print("$ ")
	eventually(t, func() bool { return out.output() == "$ " }, "the prompt")
	m.Input(&agentv1.TerminalInput{SessionId: "s1", Data: []byte("ls\n")})
	eventually(t, func() bool { return term.Typed() == "ls\n" }, "the input")
	m.Resize(&agentv1.TerminalResize{SessionId: "s1", Columns: 120, Rows: 40})
	eventually(t, func() bool { c, r := term.Size(); return c == 120 && r == 40 }, "the resize")

	term.Exit(7)
	eventually(t, func() bool { return out.exit() != nil }, "the exit")
	if e := out.exit(); e.GetExitCode() != 7 || e.GetError() != "" {
		t.Fatalf("exit = %v", e)
	}
	eventually(t, func() bool { return m.Count() == 0 }, "the session to go")
	if spec := fake.TerminalSpec(); spec.Container != "abc123" || spec.Columns != 100 || spec.Argv[0] != "/bin/sh" {
		t.Fatalf("spec = %+v", spec)
	}
}

func TestOnlyWorkloadContainersGetATerminal(t *testing.T) {
	m, fake, out := setup(t, map[string]string{"com.example": "x"})
	m.Open(context.Background(), &agentv1.TerminalOpen{SessionId: "s1", Container: "web"})
	eventually(t, func() bool { return out.exit() != nil }, "the refusal")
	if !strings.Contains(out.exit().GetError(), "not a workload") || fake.Terminal() != nil {
		t.Fatalf("exit = %v", out.exit())
	}
}

func TestIdleAndClosedSessionsEndTheProcess(t *testing.T) {
	m, fake, out := setup(t, managed)
	m.IdleTimeout = 30 * time.Millisecond
	m.Open(context.Background(), &agentv1.TerminalOpen{SessionId: "s1", Container: "web"})
	eventually(t, func() bool { return out.exit() != nil }, "the idle close")
	if !strings.Contains(out.exit().GetError(), "idle") || !fake.Terminal().Closed() {
		t.Fatalf("exit = %v", out.exit())
	}
}

func TestOutputStopsAtTheWindowUntilItIsAcknowledged(t *testing.T) {
	m, fake, out := setup(t, managed)
	m.Open(context.Background(), &agentv1.TerminalOpen{SessionId: "s1", Container: "web"})
	eventually(t, func() bool { return fake.Terminal() != nil }, "the terminal")
	total := Window * 2
	go fake.Terminal().Print(strings.Repeat("y", total))

	eventually(t, func() bool { return len(out.output()) >= Window }, "a full window")
	time.Sleep(50 * time.Millisecond)
	if n := len(out.output()); n > Window+chunkSize {
		t.Fatalf("sent %d bytes without an acknowledgement", n)
	}
	eventually(t, func() bool {
		m.Ack(&agentv1.TerminalAck{SessionId: "s1", Bytes: chunkSize})
		return len(out.output()) == total
	}, "the rest")
	m.CloseAll()
	eventually(t, func() bool { return m.Count() == 0 }, "the session to go")
}

var _ docker.Terminal = (*dockertest.FakeTerminal)(nil)
