// Package proxy manages the per-server reverse proxy (WP3.3). The control plane's IProxyProvider renders the provider
// configuration; the agent only makes the proxy container present, running and configured. Traefik discovers routes from
// the labels of other containers, so no per-route command ever reaches the agent.
package proxy

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"net"
	"net/netip"
	"os"
	"path/filepath"
	"regexp"
	"slices"
	"strconv"
	"strings"
	"sync"
	"syscall"

	agentv1 "github.com/mihaim21/aethera-forge/agent/gen/aethera/agent/v1"
	"github.com/mihaim21/aethera-forge/agent/internal/docker"
)

const (
	// ContainerName is the proxy container on every server.
	ContainerName = "aethera-traefik"
	// DefaultNetwork is joined by the proxy and by every routed application.
	DefaultNetwork = "aethera-proxy"
	// DefaultImage and DefaultVersion are used when the command leaves them empty.
	DefaultImage   = "traefik"
	DefaultVersion = "v3.6"

	configLabel = "aethera.proxy.config-sha256"
	// portsLabel holds "<http>:<https>"; a container without it was created on 80 and 443.
	portsLabel   = "aethera.proxy.ports"
	managedLabel = "aethera.managed"
	acmeVolume   = "aethera-traefik-acme"

	// DynamicDir is where the proxy container sees the dynamic configuration directory (Traefik's file provider,
	// watched: a change is picked up live without a restart).
	DynamicDir  = "/etc/traefik/dynamic"
	dynamicFile = "aethera.yml"
)

var (
	imageRe   = regexp.MustCompile(`^[a-z0-9]+([._/-][a-z0-9]+)*(:[0-9]+)?(/[a-z0-9._/-]+)?$`)
	versionRe = regexp.MustCompile(`^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$`)
)

// Manager makes the proxy present.
type Manager struct {
	Docker docker.API
	// Dir is where the rendered configuration is stored (0600).
	Dir string
	// PortInUse reports whether something on this host listens on a TCP port (nil = try to listen on it).
	PortInUse func(port uint32) bool
	// Redirect keeps visitors served while the ports change hands; nil = this agent cannot take ports over.
	Redirect Redirector
	// Timing and Ask are for tests; empty and nil mean the real ones.
	Timing Timing
	Ask    func(ctx context.Context, ip netip.Addr, site *agentv1.ProxySite) siteAnswer

	// One change at a time: a deployment ensures the proxy too, and must not find it between two ports.
	mu sync.Mutex
}

// ports are the host ports the proxy is published on.
type ports struct{ http, https uint32 }

var defaultPorts = ports{80, 443}

func (p ports) String() string { return fmt.Sprintf("%d:%d", p.http, p.https) }

func (p ports) has(port uint32) bool { return port == p.http || port == p.https }

func requestedPorts(req *agentv1.ProxyEnsure) (ports, error) {
	p := defaultPorts
	if v := req.GetHttpPort(); v != 0 {
		p.http = v
	}
	if v := req.GetHttpsPort(); v != 0 {
		p.https = v
	}
	if p.http > 65535 || p.https > 65535 || p.http == p.https {
		return p, errors.New("invalid proxy ports: two different ports between 1 and 65535 are needed")
	}
	return p, nil
}

// portsOf reads the ports a proxy container was created with.
func portsOf(c *agentv1.ContainerInfo) ports {
	h, s, ok := strings.Cut(c.GetLabels()[portsLabel], ":")
	if !ok {
		return defaultPorts
	}
	hp, err1 := strconv.ParseUint(h, 10, 16)
	sp, err2 := strconv.ParseUint(s, 10, 16)
	if err1 != nil || err2 != nil {
		return defaultPorts
	}
	return ports{uint32(hp), uint32(sp)}
}

// ensurePlan is a checked request.
type ensurePlan struct {
	ref, network, sum string
	want              ports
	res               *agentv1.ProxyEnsureResult
}

func (m *Manager) plan(req *agentv1.ProxyEnsure) (*ensurePlan, error) {
	if p := req.GetProvider(); p != "" && p != "traefik" {
		return nil, fmt.Errorf("unsupported proxy provider %q", p)
	}
	if len(req.GetConfig()) == 0 {
		return nil, errors.New("proxy configuration is required")
	}
	image := orDefault(req.GetImage(), DefaultImage)
	version := orDefault(req.GetVersion(), DefaultVersion)
	if !imageRe.MatchString(image) || !versionRe.MatchString(version) {
		return nil, errors.New("invalid proxy image or version")
	}
	want, err := requestedPorts(req)
	if err != nil {
		return nil, err
	}
	sum := sumOf(req.GetConfig())
	return &ensurePlan{
		ref: image + ":" + version, network: orDefault(req.GetNetwork(), DefaultNetwork), sum: sum, want: want,
		res: &agentv1.ProxyEnsureResult{Provider: "traefik", Version: version, ConfigSha256: sum},
	}, nil
}

func sumOf(config []byte) string {
	sum := sha256.Sum256(config)
	return hex.EncodeToString(sum[:])
}

func (m *Manager) configPath() string { return filepath.Join(m.Dir, "traefik.yml") }
func (m *Manager) dynamicDir() string { return filepath.Join(m.Dir, "dynamic") }

// config is what the proxy container reads.
type config struct{ config, dynamic []byte }

// saved reads the configuration in use; empty before the first one.
func (m *Manager) saved() (config, error) {
	read := func(path string) ([]byte, error) {
		b, err := os.ReadFile(path)
		if errors.Is(err, os.ErrNotExist) {
			return nil, nil
		}
		return b, err
	}
	var c config
	var err error
	if c.config, err = read(m.configPath()); err != nil {
		return c, err
	}
	c.dynamic, err = read(filepath.Join(m.dynamicDir(), dynamicFile))
	return c, err
}

func (m *Manager) save(c config) error {
	if err := os.WriteFile(m.configPath(), c.config, 0o600); err != nil {
		return err
	}
	_, err := writeDynamic(m.dynamicDir(), c.dynamic)
	return err
}

// Ensure creates or updates the proxy container so that it runs the given configuration.
func (m *Manager) Ensure(ctx context.Context, req *agentv1.ProxyEnsure) (*agentv1.ProxyEnsureResult, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	if err := os.MkdirAll(m.Dir, 0o700); err != nil {
		return nil, err
	}
	if req.GetTakeover() != nil {
		return m.takeover(ctx, req)
	}
	p, err := m.plan(req)
	if err != nil {
		return nil, err
	}
	want, network, sumHex, ref, res := p.want, p.network, p.sum, p.ref, p.res

	existing, err := m.Docker.ContainerInspect(ctx, ContainerName, false)
	if err != nil && !errors.Is(err, docker.ErrNotFound) {
		return nil, err
	}
	found := err == nil
	had := portsOf(existing)
	// Before anything changes: a port somebody else holds must not cost the server the proxy it has.
	if err := m.checkPorts(ctx, want, existing); err != nil {
		return nil, err
	}

	if err := m.ensureNetwork(ctx, network); err != nil {
		return nil, err
	}

	cfgPath := m.configPath()
	if cur, err := os.ReadFile(cfgPath); err != nil || string(cur) != string(req.GetConfig()) {
		if err := os.WriteFile(cfgPath, req.GetConfig(), 0o600); err != nil {
			return nil, err
		}
		res.Changed = true
	}
	// The dynamic file is not part of the config hash: Traefik reloads it by itself, the container stays.
	dynChanged, err := writeDynamic(m.dynamicDir(), req.GetDynamicConfig())
	if err != nil {
		return nil, err
	}
	res.Changed = res.Changed || dynChanged

	if found {
		same := existing.GetLabels()[configLabel] == sumHex && existing.GetImage() == ref && had == want
		running := existing.GetState() == agentv1.ContainerState_CONTAINER_STATE_RUNNING
		if same && running {
			res.ContainerId, res.Running = existing.GetId(), true
			return res, nil
		}
		if same && !running {
			if err := m.Docker.ContainerStart(ctx, ContainerName); err != nil {
				return nil, err
			}
			res.ContainerId, res.Running, res.Changed = existing.GetId(), true, true
			return res, nil
		}
		if !req.GetRestartOnChange() && running && existing.GetImage() == ref && had == want {
			// The file changed but the caller does not want a restart; Traefik watches the file itself.
			res.ContainerId, res.Running = existing.GetId(), true
			return res, nil
		}
	}

	// Pulled while the old proxy still serves: a registry that is down changes nothing.
	if err := m.Docker.ImagePull(ctx, ref, nil, "", nil); err != nil {
		return nil, err
	}
	if found {
		if err := m.Docker.ContainerRemove(ctx, ContainerName, true, false); err != nil {
			return nil, err
		}
	}
	run := func(p ports) (string, error) {
		id, _, err := m.Docker.ContainerCreate(ctx, Spec(ref, cfgPath, m.dynamicDir(), network, sumHex, p, req.GetEnv()))
		if err != nil {
			return "", err
		}
		return id, m.Docker.ContainerStart(ctx, id)
	}
	id, err := run(want)
	if err != nil {
		if !found || had == want {
			return nil, err
		}
		// The port was taken between the check and the start: back to the ports that worked.
		_ = m.Docker.ContainerRemove(ctx, ContainerName, true, false)
		if _, rerr := run(had); rerr != nil {
			return nil, fmt.Errorf("the proxy did not start on ports %s (%w) and could not go back to %s: %v", want, err, had, rerr)
		}
		return nil, fmt.Errorf("the proxy did not start on ports %s, it is back on %s: %w", want, had, err)
	}
	res.ContainerId, res.Running, res.Changed = id, true, true
	return res, nil
}

// checkPorts refuses ports held by something other than the proxy itself and the containers in leaving, naming the container when it is one.
func (m *Manager) checkPorts(ctx context.Context, want ports, own *agentv1.ContainerInfo, leaving ...string) error {
	var mine ports
	if own.GetState() == agentv1.ContainerState_CONTAINER_STATE_RUNNING {
		mine = portsOf(own)
	}
	if want == mine {
		return nil
	}
	list, err := m.Docker.ContainerList(ctx, false, nil, "")
	if err != nil {
		return err
	}
	inUse := m.PortInUse
	if inUse == nil {
		inUse = portInUse
	}
	for _, port := range []uint32{want.http, want.https} {
		if mine.has(port) {
			continue
		}
		freed := false
		for _, c := range list {
			name := strings.TrimPrefix(c.GetName(), "/")
			if name == ContainerName {
				continue
			}
			for _, pm := range c.GetPorts() {
				if pm.GetHostPort() == port && pm.GetProtocol() != agentv1.PortProtocol_PORT_PROTOCOL_UDP {
					if slices.Contains(leaving, name) {
						freed = true
						continue
					}
					return fmt.Errorf("%w: port %d is used by the container %s; choose other proxy ports for this server", docker.ErrConflict, port, name)
				}
			}
		}
		if !freed && inUse(port) {
			return fmt.Errorf("%w: port %d is used by another program on this server; choose other proxy ports for this server", docker.ErrConflict, port)
		}
	}
	return nil
}

// portInUse tries to listen. Only "address in use" counts: an agent that may not bind a low port cannot tell, and Docker will.
func portInUse(port uint32) bool {
	l, err := net.Listen("tcp", fmt.Sprintf(":%d", port))
	if err != nil {
		return errors.Is(err, syscall.EADDRINUSE)
	}
	_ = l.Close()
	return false
}

// Spec is the container definition of the proxy. It mounts the docker socket read-only because Traefik's docker provider
// needs it; this is the one place the agent hands the socket to a container, and it is not reachable through any command.
func Spec(image, cfgPath, dynDir, network, cfgSum string, p ports, env []*agentv1.EnvVar) *agentv1.ContainerSpec {
	return &agentv1.ContainerSpec{
		Image: image, Name: ContainerName,
		Labels: map[string]string{managedLabel: "true", "aethera.role": "proxy", configLabel: cfgSum, portsLabel: p.String(), "traefik.enable": "false"},
		Env:    env,
		Ports: []*agentv1.PortMapping{
			{ContainerPort: 80, HostPort: p.http, Protocol: agentv1.PortProtocol_PORT_PROTOCOL_TCP},
			{ContainerPort: 443, HostPort: p.https, Protocol: agentv1.PortProtocol_PORT_PROTOCOL_TCP},
		},
		Mounts: []*agentv1.VolumeMount{
			{Type: agentv1.MountType_MOUNT_TYPE_BIND, Source: "/var/run/docker.sock", Target: "/var/run/docker.sock", ReadOnly: true},
			{Type: agentv1.MountType_MOUNT_TYPE_BIND, Source: filepath.ToSlash(cfgPath), Target: "/etc/traefik/traefik.yml", ReadOnly: true},
			// A directory, not the file: a bind-mounted file keeps pointing at the old inode after an atomic replace.
			{Type: agentv1.MountType_MOUNT_TYPE_BIND, Source: filepath.ToSlash(dynDir), Target: DynamicDir, ReadOnly: true},
			{Type: agentv1.MountType_MOUNT_TYPE_VOLUME, Source: acmeVolume, Target: "/acme"},
		},
		Networks:      []*agentv1.NetworkAttachment{{Network: network}},
		RestartPolicy: &agentv1.RestartPolicy{Name: agentv1.RestartPolicyName_RESTART_POLICY_NAME_UNLESS_STOPPED},
		CapDrop:       []string{"ALL"},
	}
}

// writeDynamic makes dir/aethera.yml hold content (atomically, through a rename the file provider's watcher sees) and
// removes it when content is empty. It reports whether anything changed.
func writeDynamic(dir string, content []byte) (bool, error) {
	if err := os.MkdirAll(dir, 0o755); err != nil {
		return false, err
	}
	path := filepath.Join(dir, dynamicFile)
	cur, err := os.ReadFile(path)
	exists := err == nil
	if len(content) == 0 {
		if !exists {
			return false, nil
		}
		return true, os.Remove(path)
	}
	if exists && string(cur) == string(content) {
		return false, nil
	}
	tmp, err := os.CreateTemp(dir, ".aethera-*.tmp")
	if err != nil {
		return false, err
	}
	defer os.Remove(tmp.Name())
	if _, err := tmp.Write(content); err != nil {
		tmp.Close()
		return false, err
	}
	// Traefik runs as the image's user and must read it; the file holds routes only, never a secret.
	if err := tmp.Chmod(0o644); err != nil {
		tmp.Close()
		return false, err
	}
	if err := tmp.Close(); err != nil {
		return false, err
	}
	return true, os.Rename(tmp.Name(), path)
}

func (m *Manager) ensureNetwork(ctx context.Context, name string) error {
	if _, err := m.Docker.NetworkInspect(ctx, name); err == nil {
		return nil
	} else if !errors.Is(err, docker.ErrNotFound) {
		return err
	}
	_, err := m.Docker.NetworkCreate(ctx, &agentv1.NetworkCreate{
		Name: name, Attachable: true, IfNotExists: true, Labels: map[string]string{managedLabel: "true"},
	})
	return err
}

func orDefault(v, d string) string {
	if strings.TrimSpace(v) == "" {
		return d
	}
	return v
}
