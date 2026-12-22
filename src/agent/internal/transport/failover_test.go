package transport

import (
	"context"
	"crypto/tls"
	"io"
	"log/slog"
	"net"
	"testing"
	"time"

	agentv1 "github.com/mihaim21/aethera-forge/agent/gen/aethera/agent/v1"
	"github.com/mihaim21/aethera-forge/agent/internal/enroll"
	"github.com/mihaim21/aethera-forge/agent/internal/fakecp"
	"github.com/mihaim21/aethera-forge/agent/internal/pki"
	"github.com/mihaim21/aethera-forge/agent/internal/state"
)

type stubHandler struct {
	serverID string
	welcomed chan *Session
}

func (h *stubHandler) Hello(uint32) *agentv1.Hello {
	return &agentv1.Hello{ServerId: h.serverID, AgentVersion: "test", ProtocolVersion: 1}
}
func (h *stubHandler) DockerStatus() agentv1.DockerStatus {
	return agentv1.DockerStatus_DOCKER_STATUS_RUNNING
}
func (h *stubHandler) RunningCommands() uint32 { return 0 }
func (h *stubHandler) OnWelcome(s *Session) {
	if h.welcomed != nil {
		select {
		case h.welcomed <- s:
		default:
		}
	}
}
func (h *stubHandler) OnControl(*Session, *agentv1.ControlMessage) {}
func (h *stubHandler) OnSessionEnd(*Session)                       {}
func (h *stubHandler) OnUpgradeRequired(*agentv1.Disconnect)       {}

func closedAddr(t *testing.T) string {
	t.Helper()
	ln, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	addr := ln.Addr().String()
	_ = ln.Close()
	return addr
}

func TestClientFailoverAndKeepsWorkingEndpoint(t *testing.T) {
	cp, err := fakecp.Start("tok-failover", "srv-fo")
	if err != nil {
		t.Fatal(err)
	}
	defer cp.Stop()

	dir := state.Dir(t.TempDir())
	if _, err := enroll.Enroll(context.Background(), enroll.Params{
		Endpoint: cp.Addr, Token: "tok-failover", CASHA256: cp.CA.Fingerprint, Dir: dir, Version: "test",
	}); err != nil {
		t.Fatal(err)
	}

	dead := closedAddr(t)
	h := &stubHandler{serverID: "srv-fo", welcomed: make(chan *Session, 4)}
	c := New(Options{
		Endpoint:  dead,
		Endpoints: []string{dead, cp.Addr},
		TLS: func() (*tls.Config, error) {
			return pki.MTLSConfig(cp.Addr, dir.CertPath(), dir.KeyPath(), dir.CAPath(), false)
		},
		Handler: h,
		Clock:   &manualClock{now: time.Unix(1_700_000_000, 0)},
		Rand:    func() float64 { return 0 },
		Logger:  slog.New(slog.NewTextHandler(io.Discard, nil)),
	})

	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	done := make(chan error, 1)
	go func() { done <- c.Run(ctx) }()

	var conn1 *fakecp.Conn
	select {
	case conn1 = <-cp.Conns():
	case <-time.After(5 * time.Second):
		t.Fatal("client did not fail over to healthy endpoint")
	}
	if got := c.ActiveEndpoint(); got != cp.Addr {
		t.Fatalf("ActiveEndpoint() = %q, want %q", got, cp.Addr)
	}

	// Closing an already-welcomed session must keep the working endpoint.
	conn1.Close()
	select {
	case conn2 := <-cp.Conns():
		conn2.Close()
	case <-time.After(5 * time.Second):
		t.Fatal("client did not reconnect to working endpoint")
	}
	if got := c.ActiveEndpoint(); got != cp.Addr {
		t.Fatalf("ActiveEndpoint() after disconnect = %q, want %q", got, cp.Addr)
	}

	// Reload must not advance to the dead endpoint.
	c.Reload()
	select {
	case conn3 := <-cp.Conns():
		if got := c.ActiveEndpoint(); got != cp.Addr {
			t.Fatalf("ActiveEndpoint() after reload = %q, want %q", got, cp.Addr)
		}
		_ = conn3.Send(&agentv1.ControlMessage{Payload: &agentv1.ControlMessage_Disconnect{
			Disconnect: &agentv1.Disconnect{Reason: agentv1.DisconnectReason_DISCONNECT_REASON_REVOKED},
		}})
	case <-time.After(5 * time.Second):
		t.Fatal("client did not reconnect on reload")
	}

	select {
	case err := <-done:
		if err != ErrRevoked {
			t.Fatalf("Run = %v, want ErrRevoked", err)
		}
	case <-time.After(5 * time.Second):
		t.Fatal("Run did not exit on REVOKED")
	}
	if got := c.ActiveEndpoint(); got != cp.Addr {
		t.Fatalf("ActiveEndpoint() after REVOKED = %q, want %q", got, cp.Addr)
	}
}

func TestClientSetEndpointsPreservesCurrentWhenPresent(t *testing.T) {
	c := New(Options{Endpoint: "a:9443", Endpoints: []string{"a:9443", "b:9443", "c:9443"}})
	c.advanceEndpoint() // now at b:9443
	if got := c.ActiveEndpoint(); got != "b:9443" {
		t.Fatalf("got %q, want b:9443", got)
	}
	// Empty list is ignored.
	c.SetEndpoints(nil)
	if got := c.ActiveEndpoint(); got != "b:9443" {
		t.Fatalf("empty SetEndpoints changed active to %q", got)
	}
	// Current endpoint stays active if still present.
	c.SetEndpoints([]string{"c:9443", "b:9443", "d:9443"})
	if got := c.ActiveEndpoint(); got != "b:9443" {
		t.Fatalf("got %q, want b:9443", got)
	}
	// If removed, wraps back to index 0.
	c.SetEndpoints([]string{"d:9443", "e:9443"})
	if got := c.ActiveEndpoint(); got != "d:9443" {
		t.Fatalf("got %q, want d:9443", got)
	}
}
