package proxy

import (
	"context"
	"errors"
	"net"
	"runtime"
	"strings"
	"testing"

	agentv1 "github.com/mihaim21/aethera-forge/agent/gen/aethera/agent/v1"
	"github.com/mihaim21/aethera-forge/agent/internal/docker"
	"github.com/mihaim21/aethera-forge/agent/internal/docker/dockertest"
)

func ensureOn(http, https uint32) *agentv1.ProxyEnsure {
	return &agentv1.ProxyEnsure{Config: []byte("a: 1\n"), RestartOnChange: true, HttpPort: http, HttpsPort: https}
}

func runningProxy(t *testing.T, f *dockertest.Fake) *agentv1.ContainerInfo {
	t.Helper()
	c, err := f.ContainerInspect(context.Background(), ContainerName, false)
	if err != nil || c.GetState() != agentv1.ContainerState_CONTAINER_STATE_RUNNING {
		t.Fatalf("proxy = %v, %v", c, err)
	}
	return c
}

func hostPorts(c *agentv1.ContainerInfo) ports {
	return ports{c.GetPorts()[0].GetHostPort(), c.GetPorts()[1].GetHostPort()}
}

// The Coolify case: its proxy holds 80 and 443.
func addForeignProxy(f *dockertest.Fake) {
	f.Containers["coolify"] = &agentv1.ContainerInfo{
		Id: "coolify", Name: "coolify-proxy", State: agentv1.ContainerState_CONTAINER_STATE_RUNNING,
		Ports: []*agentv1.PortMapping{{ContainerPort: 80, HostPort: 80}, {ContainerPort: 443, HostPort: 443}},
	}
}

func TestProxyComesUpNextToAnotherOne(t *testing.T) {
	m, f := newManager(t)
	addForeignProxy(f)

	if _, err := m.Ensure(context.Background(), ensureOn(0, 0)); !errors.Is(err, docker.ErrConflict) || !strings.Contains(err.Error(), "coolify-proxy") {
		t.Fatalf("err = %v, want a conflict that names coolify-proxy", err)
	}
	if len(f.Created) != 0 {
		t.Fatal("a proxy was created on ports that are taken")
	}

	res, err := m.Ensure(context.Background(), ensureOn(18080, 18443))
	if err != nil || !res.GetRunning() {
		t.Fatalf("res = %v, %v", res, err)
	}
	c := runningProxy(t, f)
	if got := hostPorts(c); got != (ports{18080, 18443}) {
		t.Fatalf("ports = %v", got)
	}
	if c.GetPorts()[0].GetContainerPort() != 80 || c.GetPorts()[1].GetContainerPort() != 443 {
		t.Fatal("the entry points inside the container must stay on 80 and 443")
	}
	if again, err := m.Ensure(context.Background(), ensureOn(18080, 18443)); err != nil || again.GetChanged() || len(f.Created) != 1 {
		t.Fatalf("again = %v, %v, created=%d", again, err, len(f.Created))
	}
}

func TestPortChangeTakesOverOnceTheOtherProxyIsGone(t *testing.T) {
	m, f := newManager(t)
	addForeignProxy(f)
	if _, err := m.Ensure(context.Background(), ensureOn(18080, 18443)); err != nil {
		t.Fatal(err)
	}
	before := runningProxy(t, f).GetId()

	if _, err := m.Ensure(context.Background(), ensureOn(80, 443)); !errors.Is(err, docker.ErrConflict) {
		t.Fatalf("err = %v, want a conflict", err)
	}
	if runningProxy(t, f).GetId() != before {
		t.Fatal("a refused port change replaced the running proxy")
	}

	delete(f.Containers, "coolify")
	if _, err := m.Ensure(context.Background(), ensureOn(80, 443)); err != nil {
		t.Fatal(err)
	}
	if got := hostPorts(runningProxy(t, f)); got != defaultPorts {
		t.Fatalf("ports = %v", got)
	}
}

func TestPortChangeGoesBackWhenTheNewProxyDoesNotStart(t *testing.T) {
	m, f := newManager(t)
	if _, err := m.Ensure(context.Background(), ensureOn(18080, 18443)); err != nil {
		t.Fatal(err)
	}
	f.StartErr = func(c *agentv1.ContainerInfo) error {
		if hostPorts(c) == defaultPorts {
			return errors.New("port is already allocated")
		}
		return nil
	}
	_, err := m.Ensure(context.Background(), ensureOn(80, 443))
	if err == nil || !strings.Contains(err.Error(), "back on 18080:18443") {
		t.Fatalf("err = %v", err)
	}
	if got := hostPorts(runningProxy(t, f)); got != (ports{18080, 18443}) {
		t.Fatalf("ports = %v", got)
	}
}

func TestAProxyFromAnOlderAgentIsNotReplaced(t *testing.T) {
	m, f := newManager(t)
	if _, err := m.Ensure(context.Background(), ensureOn(0, 0)); err != nil {
		t.Fatal(err)
	}
	for _, c := range f.Containers {
		delete(c.Labels, portsLabel) // what a version without the label created
	}
	res, err := m.Ensure(context.Background(), ensureOn(80, 443))
	if err != nil || res.GetChanged() || len(f.Created) != 1 {
		t.Fatalf("res = %v, %v, created=%d", res, err, len(f.Created))
	}
}

func TestAFailedPullKeepsTheOldProxy(t *testing.T) {
	m, f := newManager(t)
	if _, err := m.Ensure(context.Background(), ensureOn(0, 0)); err != nil {
		t.Fatal(err)
	}
	f.PullErr = errors.New("registry is down")
	if _, err := m.Ensure(context.Background(), ensureOn(18080, 18443)); err == nil {
		t.Fatal("the pull error was lost")
	}
	runningProxy(t, f)
}

func TestInvalidPortsAreRefused(t *testing.T) {
	m, _ := newManager(t)
	for _, p := range []ports{{8080, 8080}, {443, 0}, {70000, 443}, {80, 70000}} {
		if _, err := m.Ensure(context.Background(), ensureOn(p.http, p.https)); err == nil {
			t.Errorf("%v accepted", p)
		}
	}
}

func TestPortInUse(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("the agent runs on Linux; Windows reports a taken port with another error")
	}
	l, err := net.Listen("tcp", ":0")
	if err != nil {
		t.Skip(err)
	}
	port := uint32(l.Addr().(*net.TCPAddr).Port)
	if !portInUse(port) {
		t.Error("a listening port was reported free")
	}
	l.Close()
	if portInUse(port) {
		t.Error("a closed port was reported in use")
	}
}
