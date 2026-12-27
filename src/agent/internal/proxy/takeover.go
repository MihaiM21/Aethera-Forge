package proxy

import (
	"context"
	"crypto/tls"
	"errors"
	"fmt"
	"net"
	"net/http"
	"net/netip"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"time"

	agentv1 "github.com/mihaim21/aethera-forge/agent/gen/aethera/agent/v1"
	"github.com/mihaim21/aethera-forge/agent/internal/docker"
)

// interimName serves visitors while the two proxies exchange the ports.
const interimName = "aethera-traefik-interim"

// Redirector sends new connections for ports of this host to a container for a while (package redirect).
type Redirector interface {
	On(target netip.Addr, ports []uint16, ttl time.Duration) error
	Off() error
}

// Timing of a takeover; tests shorten it.
type Timing struct {
	// Ready is how long a proxy may take to serve every site.
	Ready time.Duration
	// Drain is what the proxy that leaves gets for the requests it still has. Nobody waits for it: new visitors are elsewhere.
	Drain time.Duration
	// Redirect ends by itself after this long, more than everything between On and Off can take.
	Redirect time.Duration
	Retry    time.Duration
	// Settle passes before a proxy that gets no new connections is stopped. The kernel accepts connections for a program before the program
	// does: those that wait in its queue when it stops are reset, although their visitors came in time.
	Settle time.Duration
}

var defaultTiming = Timing{Ready: 40 * time.Second, Drain: 30 * time.Second, Redirect: 5 * time.Minute, Retry: 300 * time.Millisecond, Settle: 2 * time.Second}

// siteAnswer is what a site says: its status (0: nothing) and whether it had a certificate for its name.
type siteAnswer struct {
	status int
	cert   bool
}

func (a siteAnswer) works() bool { return a.status > 0 && a.status < 500 }

// goodAfter: as good as it was before. A site that did not work before decides nothing.
func (a siteAnswer) goodAfter(before siteAnswer) bool {
	if !before.works() {
		return true
	}
	return a.works() && (a.status != http.StatusNotFound || before.status == http.StatusNotFound) && (a.cert || !before.cert)
}

func (a siteAnswer) String() string {
	switch {
	case a.status == 0:
		return "nothing"
	case !a.cert:
		return strconv.Itoa(a.status) + " without a certificate for its name"
	}
	return strconv.Itoa(a.status)
}

// takeover exchanges ports 80 and 443 with another platform's proxy, in either direction. Visitors are never without a proxy:
//
//  1. an interim proxy starts with the configuration and the certificates it needs, and every site is tried on it;
//  2. new connections are redirected to it, and the proxy that holds the ports finishes the ones it has and stops;
//  3. the other proxy starts on the ports, every site is tried on it, and the redirection ends.
//
// Until step 2 nothing has changed. Later, a failure starts the proxy that was there again before the redirection ends.
func (m *Manager) takeover(ctx context.Context, req *agentv1.ProxyEnsure) (*agentv1.ProxyEnsureResult, error) {
	p, err := m.plan(req)
	if err != nil {
		return nil, err
	}
	t := req.GetTakeover()
	platform, err := platformOf(t.GetPlatform())
	if err != nil {
		return nil, err
	}
	other, err := m.Docker.ContainerInspect(ctx, platform.container, false)
	if err != nil {
		return nil, fmt.Errorf("the other platform's proxy: %w", err)
	}
	existing, err := m.Docker.ContainerInspect(ctx, ContainerName, false)
	if err != nil && !errors.Is(err, docker.ErrNotFound) {
		return nil, err
	}
	running := func(c *agentv1.ContainerInfo) bool {
		return c.GetState() == agentv1.ContainerState_CONTAINER_STATE_RUNNING
	}
	had := portsOf(existing)
	if running(existing) && had == p.want && running(other) == t.GetGiveBack() {
		p.res.ContainerId, p.res.Running = existing.GetId(), true // done by an earlier attempt
		return p.res, nil
	}
	if m.Redirect == nil {
		return nil, errors.New("this agent cannot take ports over")
	}
	if t.GetGiveBack() && p.want.has(80) || t.GetGiveBack() && p.want.has(443) {
		return nil, fmt.Errorf("%w: other ports than 80 and 443 are needed to give those back", docker.ErrInvalid)
	}
	if err := m.checkPorts(ctx, p.want, existing, platform.container); err != nil {
		return nil, err
	}
	if err := m.ensureNetwork(ctx, p.network); err != nil {
		return nil, err
	}
	if err := m.Docker.ImagePull(ctx, p.ref, nil, "", nil); err != nil {
		return nil, err
	}
	old, err := m.saved()
	if err != nil {
		return nil, err
	}

	// ---- 1. the interim proxy
	leaving, interimConfig, interimDynamic := other, req.GetConfig(), req.GetDynamicConfig()
	if t.GetGiveBack() {
		// The certificates belong to the configuration that is in use now.
		leaving, interimConfig, interimDynamic = existing, old.config, old.dynamic
	}
	// Nothing may stay behind that carries on when this command is over.
	defer func() { _ = m.Docker.ContainerRemove(context.WithoutCancel(ctx), interimName, true, false) }()
	interimIP, imported, err := m.startInterim(ctx, p, req.GetEnv(), interimConfig, interimDynamic, platform, !t.GetGiveBack())
	if err != nil {
		return nil, fmt.Errorf("nothing was changed: %w", err)
	}
	p.res.CertificatesImported = imported
	before := map[int]siteAnswer{}
	if ip, ok := address(leaving); ok && running(leaving) {
		before = m.askAll(ctx, ip, t.GetSites())
	}
	if err := m.waitFor(ctx, interimIP, t.GetSites(), before); err != nil {
		return nil, fmt.Errorf("nothing was changed: %w", err)
	}

	// ---- 2. from here on nothing may stop half way
	ctx = context.WithoutCancel(ctx)
	if err := m.Redirect.On(interimIP, []uint16{80, 443}, m.timing().Redirect); err != nil {
		return nil, fmt.Errorf("nothing was changed: %w", err)
	}
	defer m.Redirect.Off()
	time.Sleep(m.timing().Settle)
	drain := m.timing().Drain
	start := func(c config, ports ports) (string, error) {
		if err := m.save(c); err != nil {
			return "", err
		}
		if err := m.Docker.ContainerRemove(ctx, ContainerName, true, false); err != nil && !errors.Is(err, docker.ErrNotFound) {
			return "", err
		}
		id, _, err := m.Docker.ContainerCreate(ctx, Spec(p.ref, m.configPath(), m.dynamicDir(), p.network, sumOf(c.config), ports, req.GetEnv()))
		if err != nil {
			return "", err
		}
		return id, m.Docker.ContainerStart(ctx, id)
	}
	arrived := func(container string) error {
		c, err := m.Docker.ContainerInspect(ctx, container, false)
		if err != nil {
			return err
		}
		ip, ok := address(c)
		if !ok || !running(c) {
			return fmt.Errorf("%s does not run: %s", container, c.GetStatus())
		}
		return m.waitFor(ctx, ip, t.GetSites(), before)
	}
	wanted := config{req.GetConfig(), req.GetDynamicConfig()}

	if t.GetGiveBack() {
		if running(existing) {
			if err := m.Docker.ContainerStop(ctx, ContainerName, &drain); err != nil {
				return nil, err
			}
		}
		id, err := start(wanted, p.want)
		if err == nil {
			if err = m.Docker.ContainerStart(ctx, platform.container); err == nil {
				err = arrived(platform.container)
				// Caddy goes on reading the containers for a moment after its start, and every new configuration can cost a connection.
				time.Sleep(4 * m.timing().Settle)
			}
		}
		if err != nil {
			_ = m.Docker.ContainerStop(ctx, platform.container, &drain)
			return nil, m.back(err, func() error {
				if _, err := start(old, had); err != nil {
					return err
				}
				return arrived(ContainerName)
			})
		}
		p.res.ContainerId = id
	} else {
		if running(other) {
			if err := m.Docker.ContainerStop(ctx, platform.container, &drain); err != nil {
				return nil, m.back(err, func() error { return m.Docker.ContainerStart(ctx, platform.container) })
			}
		}
		id, err := start(wanted, p.want)
		if err == nil {
			err = arrived(ContainerName)
		}
		if err != nil {
			return nil, m.back(err, func() error {
				if existing != nil {
					if _, err := start(old, had); err != nil {
						return err
					}
				} else if err := m.Docker.ContainerRemove(ctx, ContainerName, true, false); err != nil && !errors.Is(err, docker.ErrNotFound) {
					return err
				}
				if err := m.Docker.ContainerStart(ctx, platform.container); err != nil {
					return err
				}
				return arrived(platform.container)
			})
		}
		p.res.ContainerId = id
	}

	// ---- 3. the redirection ends; the interim proxy finishes what it has
	if err := m.Redirect.Off(); err != nil {
		return nil, err
	}
	time.Sleep(m.timing().Settle)
	_ = m.Docker.ContainerStop(ctx, interimName, &drain)
	p.res.Running, p.res.Changed = true, true
	return p.res, nil
}

// back undoes a takeover and says how that went.
func (m *Manager) back(cause error, undo func() error) error {
	if err := undo(); err != nil {
		return fmt.Errorf("%w; going back did not work either: %v", cause, err)
	}
	return fmt.Errorf("the proxy that was there has the ports again: %w", cause)
}

func (m *Manager) startInterim(
	ctx context.Context, p *ensurePlan, env []*agentv1.EnvVar, cfg, dynamic []byte, platform otherPlatform, importCerts bool,
) (netip.Addr, []string, error) {
	var none netip.Addr
	cfgPath, dynDir := filepath.Join(m.Dir, "traefik-interim.yml"), filepath.Join(m.Dir, "dynamic-interim")
	if len(cfg) == 0 {
		return none, nil, errors.New("the configuration in use is not known")
	}
	if err := os.WriteFile(cfgPath, cfg, 0o600); err != nil {
		return none, nil, err
	}
	if _, err := writeDynamic(dynDir, dynamic); err != nil {
		return none, nil, err
	}
	spec := Spec(p.ref, cfgPath, dynDir, p.network, sumOf(cfg), ports{}, env)
	spec.Name = interimName
	spec.Labels["aethera.role"] = "proxy-interim"
	delete(spec.Labels, portsLabel)
	spec.RestartPolicy = nil
	for _, port := range spec.Ports {
		// Docker's firewall only lets connections to published ports of a container in, so it needs some, which nobody else can use.
		free, err := freePort()
		if err != nil {
			return none, nil, err
		}
		port.HostIp, port.HostPort = "127.0.0.1", free
	}
	if err := m.Docker.ContainerRemove(ctx, interimName, true, false); err != nil && !errors.Is(err, docker.ErrNotFound) {
		return none, nil, err
	}
	id, _, err := m.Docker.ContainerCreate(ctx, spec)
	if err != nil {
		return none, nil, err
	}
	var imported []string
	if importCerts {
		certs, err := m.readCertificates(ctx, platform)
		if err != nil {
			return none, nil, err
		}
		if imported, err = m.importCertificates(ctx, id, certs); err != nil {
			return none, nil, err
		}
	}
	if err := m.Docker.ContainerStart(ctx, id); err != nil {
		return none, nil, err
	}
	c, err := m.Docker.ContainerInspect(ctx, id, false)
	if err != nil {
		return none, nil, err
	}
	ip, ok := address(c)
	if !ok {
		return none, nil, errors.New("the interim proxy has no address")
	}
	return ip, imported, nil
}

func freePort() (uint32, error) {
	l, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		return 0, err
	}
	defer l.Close()
	return uint32(l.Addr().(*net.TCPAddr).Port), nil
}

// address is an IPv4 address of the container.
func address(c *agentv1.ContainerInfo) (netip.Addr, bool) {
	for _, n := range c.GetNetworks() {
		if ip, err := netip.ParseAddr(n.GetIpAddress()); err == nil && ip.Is4() {
			return ip, true
		}
	}
	return netip.Addr{}, false
}

func (m *Manager) timing() Timing {
	if m.Timing == (Timing{}) {
		return defaultTiming
	}
	return m.Timing
}

// waitFor returns when every site works on the proxy at ip as well as it did before, or says which one does not.
func (m *Manager) waitFor(ctx context.Context, ip netip.Addr, sites []*agentv1.ProxySite, before map[int]siteAnswer) error {
	deadline := time.Now().Add(m.timing().Ready)
	for {
		var bad []string
		for i, a := range m.askAll(ctx, ip, sites) {
			if was, known := before[i]; known && !a.goodAfter(was) {
				bad = append(bad, fmt.Sprintf("%s answered %s and now %s", siteURL(sites[i]), was, a))
			}
		}
		if len(bad) == 0 && m.listens(ctx, ip) {
			return nil
		}
		if len(bad) == 0 {
			bad = []string{"the proxy does not listen"}
		}
		if ctx.Err() != nil || time.Now().After(deadline) {
			return fmt.Errorf("not every site works through the new proxy: %s", strings.Join(bad, "; "))
		}
		select {
		case <-ctx.Done():
		case <-time.After(m.timing().Retry):
		}
	}
}

func (m *Manager) askAll(ctx context.Context, ip netip.Addr, sites []*agentv1.ProxySite) map[int]siteAnswer {
	ask := m.Ask
	if ask == nil {
		ask = askSite
	}
	var wg sync.WaitGroup
	var mu sync.Mutex
	out := make(map[int]siteAnswer, len(sites))
	for i, s := range sites {
		wg.Go(func() {
			a := ask(ctx, ip, s)
			mu.Lock()
			defer mu.Unlock()
			out[i] = a
		})
	}
	wg.Wait()
	return out
}

func (m *Manager) listens(ctx context.Context, ip netip.Addr) bool {
	if m.Ask != nil {
		return true
	}
	for _, port := range []uint16{80, 443} {
		d := net.Dialer{Timeout: 2 * time.Second}
		c, err := d.DialContext(ctx, "tcp", netip.AddrPortFrom(ip, port).String())
		if err != nil {
			return false
		}
		c.Close()
	}
	return true
}

func siteURL(s *agentv1.ProxySite) string {
	scheme := "http"
	if s.GetHttps() {
		scheme = "https"
	}
	return scheme + "://" + s.GetHost() + "/" + strings.TrimPrefix(s.GetPath(), "/")
}

// askSite asks the proxy at ip for the site as a visitor would. The certificate has to be one for the name; who issued it is not judged.
func askSite(ctx context.Context, ip netip.Addr, s *agentv1.ProxySite) siteAnswer {
	port := uint16(80)
	if s.GetHttps() {
		port = 443
	}
	tr := &http.Transport{
		DialContext: func(ctx context.Context, _, _ string) (net.Conn, error) {
			d := net.Dialer{Timeout: 3 * time.Second}
			return d.DialContext(ctx, "tcp", netip.AddrPortFrom(ip, port).String())
		},
		TLSClientConfig:   &tls.Config{ServerName: s.GetHost(), InsecureSkipVerify: true}, // checked below, without the issuer
		DisableKeepAlives: true,
	}
	c := http.Client{Transport: tr, Timeout: 8 * time.Second, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, siteURL(s), nil)
	if err != nil {
		return siteAnswer{}
	}
	res, err := c.Do(req)
	if err != nil {
		return siteAnswer{}
	}
	defer res.Body.Close()
	a := siteAnswer{status: res.StatusCode, cert: !s.GetHttps()}
	if res.TLS != nil && len(res.TLS.PeerCertificates) > 0 {
		leaf := res.TLS.PeerCertificates[0]
		a.cert = leaf.VerifyHostname(s.GetHost()) == nil && time.Now().Before(leaf.NotAfter)
	}
	return a
}
