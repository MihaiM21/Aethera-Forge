// Package mesh is the agent's side of the private network between servers (ADR 0012). With WireGuard it owns
// one interface, aethera0: it keeps a key pair in the state directory (the private key never leaves it), and
// brings the interface to the exact configuration the control plane sends (addresses, peers). With Tailscale it
// only reads the address of tailscale0. It touches nothing else on the host: no other interface, no firewall
// rule, no route outside the mesh range.
package mesh

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"log/slog"
	"math"
	"net"
	"net/netip"
	"os"
	"runtime"
	"sort"
	"sync"

	"golang.zx2c4.com/wireguard/wgctrl/wgtypes"
	"google.golang.org/protobuf/types/known/timestamppb"

	agentv1 "github.com/mihaim21/aethera-forge/agent/gen/aethera/agent/v1"
	"github.com/mihaim21/aethera-forge/agent/internal/state"
)

// Capability strings advertised in Hello.
const (
	CapWireGuard = "mesh.wireguard"
	CapTailscale = "mesh.tailscale"
)

// Manager serves MeshApply, MeshStatus and MeshRemove.
type Manager struct {
	// KeyPath is the file the private key lives in (state.Dir.MeshKeyPath).
	KeyPath string
	// ConfigPath is the file the non-secret WireGuard config snapshot lives in (state.Dir.MeshConfigPath).
	ConfigPath string
	// Backend is the operating system side; NewBackend() when nil.
	Backend Backend
	// InterfaceName is the WireGuard interface (WireGuardInterface when empty; tests use others).
	InterfaceName string
	// ResolveEndpoint turns "host:port" into an address (net.ResolveUDPAddr when nil).
	ResolveEndpoint func(string) (*net.UDPAddr, error)
	// TailscaleAddr returns the IPv4 address of tailscale0 and whether the interface is up (the real one when nil).
	TailscaleAddr func() (addr netip.Addr, up bool, err error)
	Logger        *slog.Logger

	mu        sync.Mutex // serialises changes of the interface
	probeOnce sync.Once
	probeErr  error
}

func (m *Manager) backend() Backend {
	if m.Backend == nil {
		m.Backend = NewBackend()
	}
	return m.Backend
}

func (m *Manager) ifname() string {
	if m.InterfaceName != "" {
		return m.InterfaceName
	}
	return WireGuardInterface
}

func (m *Manager) log() *slog.Logger {
	if m.Logger != nil {
		return m.Logger
	}
	return slog.Default()
}

// WireGuardUnavailable explains why this host cannot run WireGuard interfaces (nil = it can). Probed once.
func (m *Manager) WireGuardUnavailable() error {
	m.probeOnce.Do(func() { m.probeErr = m.backend().Probe() })
	return m.probeErr
}

// Capabilities lists what this host can do: mesh.wireguard only when the kernel lets the agent create a
// WireGuard link, mesh.tailscale on Linux (the agent only reads an interface).
func (m *Manager) Capabilities() []string {
	var caps []string
	if m.WireGuardUnavailable() == nil {
		caps = append(caps, CapWireGuard)
	}
	if runtime.GOOS == "linux" {
		caps = append(caps, CapTailscale)
	}
	return caps
}

// Apply brings the mesh to the configuration in req.
func (m *Manager) Apply(_ context.Context, req *agentv1.MeshApply) (*agentv1.MeshState, error) {
	switch req.GetProvider() {
	case agentv1.MeshProvider_MESH_PROVIDER_WIREGUARD:
		return m.applyWireGuard(req)
	case agentv1.MeshProvider_MESH_PROVIDER_TAILSCALE:
		st := m.tailscaleState()
		if st.Error != "" {
			return nil, &Error{Code: agentv1.ErrorCode_ERROR_CODE_NOT_FOUND, Msg: st.Error}
		}
		return st, nil
	}
	return nil, invalid("provider is required")
}

// Status reads the interface without changing it. A problem is reported in MeshState.Error, not as a failure.
func (m *Manager) Status(_ context.Context, req *agentv1.MeshStatus) (*agentv1.MeshState, error) {
	switch req.GetProvider() {
	case agentv1.MeshProvider_MESH_PROVIDER_WIREGUARD:
		if got := req.GetInterfaceName(); got != "" && got != m.ifname() {
			return nil, violation("interface %q is not allowed: the agent manages %q only", sanitize(got), m.ifname())
		}
		return m.wireGuardState(), nil
	case agentv1.MeshProvider_MESH_PROVIDER_TAILSCALE:
		return m.tailscaleState(), nil
	}
	return nil, invalid("provider is required")
}

// persistedConfig is the non-secret WireGuard configuration written to mesh.json.
// The private key is never included here and remains strictly in mesh.key.
type persistedConfig struct {
	InterfaceName string          `json:"interface_name"`
	MTU           int             `json:"mtu"`
	Address       string          `json:"address"`
	CIDR          string          `json:"cidr"`
	ListenPort    int             `json:"listen_port"`
	Peers         []persistedPeer `json:"peers"`
}

type persistedPeer struct {
	PublicKey        string   `json:"public_key"`
	Endpoint         string   `json:"endpoint,omitempty"`
	AllowedIPs       []string `json:"allowed_ips"`
	KeepaliveSeconds int      `json:"keepalive_seconds,omitempty"`
	Name             string   `json:"name,omitempty"`
}

func toPersistedConfig(plan *Plan) persistedConfig {
	peers := make([]persistedPeer, 0, len(plan.Peers))
	for _, p := range plan.Peers {
		allowed := make([]string, 0, len(p.AllowedIPs))
		for _, ip := range p.AllowedIPs {
			allowed = append(allowed, ip.String())
		}
		peers = append(peers, persistedPeer{
			PublicKey:        p.PublicKey.String(),
			Endpoint:         p.Endpoint,
			AllowedIPs:       allowed,
			KeepaliveSeconds: int(p.Keepalive.Seconds()),
			Name:             p.Name,
		})
	}
	sort.Slice(peers, func(i, j int) bool { return peers[i].PublicKey < peers[j].PublicKey })
	return persistedConfig{
		InterfaceName: plan.Name,
		MTU:           plan.MTU,
		Address:       plan.Address.String(),
		CIDR:          plan.CIDR.String(),
		ListenPort:    plan.ListenPort,
		Peers:         peers,
	}
}

func (m *Manager) saveConfig(plan *Plan) error {
	if m.ConfigPath == "" {
		return nil
	}
	data, err := json.MarshalIndent(toPersistedConfig(plan), "", "  ")
	if err != nil {
		return err
	}
	return state.WriteFileAtomic(m.ConfigPath, data, 0o600)
}

func (m *Manager) buildLinkConfig(plan *Plan, key wgtypes.Key) (LinkConfig, error) {
	self := key.PublicKey()
	cfg := LinkConfig{
		Name: plan.Name, MTU: plan.MTU, Address: plan.Address, CIDR: plan.CIDR,
		PrivateKey: key, ListenPort: plan.ListenPort,
	}
	for _, p := range plan.Peers {
		if p.PublicKey == self {
			return LinkConfig{}, invalid("peer %s has this server's own public key", p.label())
		}
		pc := PeerConfig{PublicKey: p.PublicKey, AllowedIPs: p.AllowedIPs, Keepalive: p.Keepalive}
		if p.Endpoint != "" {
			ep, err := m.resolve(p.Endpoint)
			if err != nil {
				return LinkConfig{}, invalid("peer %s: cannot resolve the endpoint: %v", p.label(), err)
			}
			pc.Endpoint = ep
		}
		cfg.Peers = append(cfg.Peers, pc)
	}
	// A stable order keeps repeated applies identical.
	sort.Slice(cfg.Peers, func(i, j int) bool { return cfg.Peers[i].PublicKey.String() < cfg.Peers[j].PublicKey.String() })
	return cfg, nil
}

// Restore re-applies the persisted WireGuard mesh configuration from ConfigPath.
// It returns (false, nil) when ConfigPath is empty or does not exist. If KeyPath
// is missing or unreadable, Restore fails without generating a new key.
func (m *Manager) Restore() (bool, error) {
	if m.ConfigPath == "" {
		return false, nil
	}
	data, err := os.ReadFile(m.ConfigPath)
	if err != nil {
		if errors.Is(err, os.ErrNotExist) {
			return false, nil
		}
		return false, fmt.Errorf("read persisted mesh config: %w", err)
	}
	var saved persistedConfig
	dec := json.NewDecoder(bytes.NewReader(data))
	dec.DisallowUnknownFields()
	if err := dec.Decode(&saved); err != nil {
		return false, fmt.Errorf("parse persisted mesh config: %w", err)
	}
	if saved.MTU < 0 || saved.MTU > math.MaxUint32 || saved.ListenPort < 0 || saved.ListenPort > 65535 {
		return false, errors.New("persisted mesh config has out-of-range mtu or listen_port")
	}
	req := &agentv1.MeshApply{
		Provider:      agentv1.MeshProvider_MESH_PROVIDER_WIREGUARD,
		InterfaceName: saved.InterfaceName,
		Mtu:           uint32(saved.MTU),
		Address:       saved.Address,
		Cidr:          saved.CIDR,
		ListenPort:    uint32(saved.ListenPort),
		Peers:         make([]*agentv1.MeshPeer, 0, len(saved.Peers)),
	}
	for _, p := range saved.Peers {
		if p.KeepaliveSeconds < 0 || p.KeepaliveSeconds > math.MaxUint32 {
			return false, errors.New("persisted mesh config has out-of-range keepalive_seconds")
		}
		req.Peers = append(req.Peers, &agentv1.MeshPeer{
			PublicKey:                  p.PublicKey,
			Endpoint:                   p.Endpoint,
			AllowedIps:                 p.AllowedIPs,
			PersistentKeepaliveSeconds: uint32(p.KeepaliveSeconds),
			Name:                       p.Name,
		})
	}
	plan, err := ParseApply(req, m.ifname())
	if err != nil {
		return false, fmt.Errorf("invalid persisted mesh config: %w", err)
	}
	if perr := m.WireGuardUnavailable(); perr != nil {
		return false, fmt.Errorf("WireGuard is not available on this host: %w", perr)
	}

	m.mu.Lock()
	defer m.mu.Unlock()
	key, err := readKey(m.KeyPath)
	if err != nil {
		return false, fmt.Errorf("read mesh key for restore: %w", err)
	}
	cfg, err := m.buildLinkConfig(plan, key)
	if err != nil {
		return false, err
	}
	if err := m.backend().Apply(cfg); err != nil {
		return false, fmt.Errorf("restore the mesh interface: %w", err)
	}
	m.log().Info("mesh interface restored", "interface", plan.Name, "address", plan.Address.String(), "peers", len(cfg.Peers))
	return true, nil
}

// Remove deletes the WireGuard interface and keeps the key pair. A no-op when it is gone.
func (m *Manager) Remove(_ context.Context, req *agentv1.MeshRemove) error {
	if got := req.GetInterfaceName(); got != "" && got != m.ifname() {
		return violation("interface %q is not allowed: the agent manages %q only", sanitize(got), m.ifname())
	}
	if m.WireGuardUnavailable() != nil {
		return nil // nothing can exist
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	if err := m.backend().Remove(m.ifname()); err != nil {
		return &Error{Code: agentv1.ErrorCode_ERROR_CODE_INTERNAL, Msg: "remove the mesh interface: " + err.Error()}
	}
	if m.ConfigPath != "" {
		if err := os.Remove(m.ConfigPath); err != nil && !errors.Is(err, os.ErrNotExist) {
			return &Error{Code: agentv1.ErrorCode_ERROR_CODE_INTERNAL, Msg: "remove persisted mesh config: " + err.Error()}
		}
	}
	m.log().Info("mesh interface removed", "interface", m.ifname())
	return nil
}

func (m *Manager) applyWireGuard(req *agentv1.MeshApply) (*agentv1.MeshState, error) {
	plan, err := ParseApply(req, m.ifname())
	if err != nil {
		return nil, err
	}
	if perr := m.WireGuardUnavailable(); perr != nil {
		return nil, &Error{Code: agentv1.ErrorCode_ERROR_CODE_UNSUPPORTED, Msg: "WireGuard is not available on this host: " + perr.Error()}
	}

	m.mu.Lock()
	defer m.mu.Unlock()
	key, err := LoadOrCreateKey(m.KeyPath)
	if err != nil {
		return nil, &Error{Code: agentv1.ErrorCode_ERROR_CODE_INTERNAL, Msg: err.Error()}
	}
	cfg, err := m.buildLinkConfig(plan, key)
	if err != nil {
		return nil, err
	}
	if err := m.backend().Apply(cfg); err != nil {
		return nil, &Error{Code: agentv1.ErrorCode_ERROR_CODE_INTERNAL, Msg: "configure the mesh interface: " + err.Error()}
	}
	if err := m.saveConfig(plan); err != nil {
		return nil, &Error{Code: agentv1.ErrorCode_ERROR_CODE_INTERNAL, Msg: "persist the mesh configuration: " + err.Error()}
	}
	m.log().Info("mesh interface applied", "interface", plan.Name, "address", plan.Address.String(), "peers", len(cfg.Peers))
	return m.wireGuardState(), nil
}

func (p PeerPlan) label() string {
	if p.Name != "" {
		return p.Name
	}
	return p.PublicKey.String()[:8]
}

func (m *Manager) resolve(endpoint string) (*net.UDPAddr, error) {
	if m.ResolveEndpoint != nil {
		return m.ResolveEndpoint(endpoint)
	}
	return net.ResolveUDPAddr("udp", endpoint)
}

// wireGuardState reads the interface and the stored key into a MeshState.
func (m *Manager) wireGuardState() *agentv1.MeshState {
	st := &agentv1.MeshState{Provider: agentv1.MeshProvider_MESH_PROVIDER_WIREGUARD, InterfaceName: m.ifname()}
	if pub, ok, err := PublicKey(m.KeyPath); err == nil && ok {
		st.PublicKey = pub.String()
	} else if err != nil {
		st.Error = err.Error()
		return st
	}
	if err := m.WireGuardUnavailable(); err != nil {
		st.Error = "WireGuard is not available on this host: " + err.Error()
		return st
	}
	ls, err := m.backend().Read(m.ifname())
	if err != nil {
		if errors.Is(err, ErrNoLink) {
			st.Error = "the mesh interface does not exist yet"
		} else {
			st.Error = "read the mesh interface: " + err.Error()
		}
		return st
	}
	st.Up = ls.Up
	st.ListenPort = uint32(ls.ListenPort)
	for _, a := range ls.Addresses {
		st.Addresses = append(st.Addresses, a.String())
	}
	for _, p := range ls.Peers {
		ps := &agentv1.MeshPeerState{PublicKey: p.PublicKey.String(), RxBytes: p.RxBytes, TxBytes: p.TxBytes}
		if p.Endpoint != nil {
			ps.Endpoint = p.Endpoint.String()
		}
		if !p.LastHandshake.IsZero() {
			ps.LastHandshake = timestamppb.New(p.LastHandshake)
		}
		st.Peers = append(st.Peers, ps)
	}
	if !st.Up {
		st.Error = "the mesh interface is down"
	}
	return st
}

// tailscaleState reports the IPv4 address of tailscale0. The agent never logs in to Tailscale or changes it.
func (m *Manager) tailscaleState() *agentv1.MeshState {
	st := &agentv1.MeshState{Provider: agentv1.MeshProvider_MESH_PROVIDER_TAILSCALE, InterfaceName: TailscaleInterface}
	lookup := m.TailscaleAddr
	if lookup == nil {
		lookup = tailscaleAddr
	}
	addr, up, err := lookup()
	switch {
	case err != nil:
		st.Error = err.Error()
	case !addr.IsValid():
		st.Error = "tailscale0 has no IPv4 address"
	default:
		st.Up = up
		st.Addresses = []string{netip.PrefixFrom(addr, 32).String()}
		if !up {
			st.Error = "tailscale0 is down"
		}
	}
	return st
}

// tailscaleAddr reads the first IPv4 address of tailscale0.
func tailscaleAddr() (netip.Addr, bool, error) {
	ifc, err := net.InterfaceByName(TailscaleInterface)
	if err != nil {
		return netip.Addr{}, false, fmt.Errorf("the interface %s was not found: is Tailscale installed and running on this server?", TailscaleInterface)
	}
	addrs, err := ifc.Addrs()
	if err != nil {
		return netip.Addr{}, false, fmt.Errorf("read the addresses of %s: %w", TailscaleInterface, err)
	}
	for _, a := range addrs {
		if ipn, ok := a.(*net.IPNet); ok {
			if ip, ok := netip.AddrFromSlice(ipn.IP); ok && ip.Unmap().Is4() {
				return ip.Unmap(), ifc.Flags&net.FlagUp != 0, nil
			}
		}
	}
	return netip.Addr{}, ifc.Flags&net.FlagUp != 0, nil
}
