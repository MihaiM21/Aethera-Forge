package proxy

import (
	"archive/tar"
	"bytes"
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/json"
	"encoding/pem"
	"fmt"
	"math/big"
	"net/netip"
	"slices"
	"strings"
	"testing"
	"time"

	agentv1 "github.com/mihaim21/aethera-forge/agent/gen/aethera/agent/v1"
	"github.com/mihaim21/aethera-forge/agent/internal/docker/dockertest"
)

func testCertificate(t *testing.T, days int, names ...string) (chain, key []byte) {
	t.Helper()
	k, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		t.Fatal(err)
	}
	c := &x509.Certificate{SerialNumber: big.NewInt(int64(days) + 1000), Subject: pkix.Name{CommonName: names[0]}, DNSNames: names, NotBefore: time.Now().AddDate(0, 0, -200), NotAfter: time.Now().AddDate(0, 0, days)}
	der, err := x509.CreateCertificate(rand.Reader, c, c, &k.PublicKey, k)
	if err != nil {
		t.Fatal(err)
	}
	kb, _ := x509.MarshalECPrivateKey(k)
	return pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: der}), pem.EncodeToMemory(&pem.Block{Type: "EC PRIVATE KEY", Bytes: kb})
}

func tarOf(files map[string][]byte) []byte {
	var b bytes.Buffer
	w := tar.NewWriter(&b)
	for name, content := range files {
		_ = w.WriteHeader(&tar.Header{Name: name, Mode: 0o600, Size: int64(len(content)), Typeflag: tar.TypeReg})
		_, _ = w.Write(content)
	}
	_ = w.Close()
	return b.Bytes()
}

func caddyStore(t *testing.T) []byte {
	files := map[string][]byte{}
	add := func(issuer, name string, days int) {
		host := strings.ReplaceAll(name, "*", "wildcard_")
		chain, key := testCertificate(t, days, name)
		files[fmt.Sprintf("certificates/%s/%s/%s.crt", issuer, host, host)] = chain
		files[fmt.Sprintf("certificates/%s/%s/%s.key", issuer, host, host)] = key
	}
	le, zero := "acme-v02.api.letsencrypt.org-directory", "acme.zerossl.com-v2-dv90"
	add(le, "one.test", 60)
	add(zero, "one.test", 10)
	add(zero, "two.test", 40)
	add(le, "expired.test", -1)
	add("local", "internal.test", 60)
	files["certificates/"+le+"/broken.test/broken.test.crt"] = []byte("no certificate")
	files["certificates/"+le+"/broken.test/broken.test.key"] = []byte("no key")
	return tarOf(files)
}

// server plays the redirection and the sites; states is what ran when the redirection began and ended.
type server struct {
	t      *testing.T
	f      *dockertest.Fake
	states []string
	ends   int
	// fails names the container on which the site does not work.
	fails string
}

func (s *server) snapshot() string {
	var out []string
	list, _ := s.f.ContainerList(context.Background(), false, nil, "")
	for _, c := range list {
		out = append(out, fmt.Sprintf("%s:%d", strings.TrimPrefix(c.GetName(), "/"), c.GetPorts()[0].GetHostPort()))
	}
	for i, name := range out {
		if strings.HasPrefix(name, interimName) {
			out[i] = "interim"
		}
	}
	slices.Sort(out)
	return strings.Join(out, " ")
}

func (s *server) On(target netip.Addr, ports []uint16, ttl time.Duration) error {
	c, err := s.f.ContainerInspect(context.Background(), interimName, false)
	if err != nil || c.GetNetworks()[0].GetIpAddress() != target.String() || !slices.Equal(ports, []uint16{80, 443}) || ttl <= 0 {
		s.t.Errorf("redirected to %s %v for %s, want the interim proxy", target, ports, ttl)
	}
	s.states = append(s.states, s.snapshot())
	return nil
}

func (s *server) Off() error {
	if s.ends++; s.ends == 1 {
		s.states = append(s.states, s.snapshot())
	}
	return nil
}

func (s *server) ask(_ context.Context, ip netip.Addr, site *agentv1.ProxySite) siteAnswer {
	list, _ := s.f.ContainerList(context.Background(), false, nil, "")
	for _, c := range list {
		if a, ok := address(c); ok && a == ip && c.GetName() != s.fails {
			return siteAnswer{status: 200, cert: true}
		}
	}
	return siteAnswer{status: 404, cert: true}
}

func takeoverServer(t *testing.T) (*Manager, *dockertest.Fake, *server) {
	t.Helper()
	m, f := newManager(t)
	addForeignProxy(f)
	f.Containers["coolify"].Networks = []*agentv1.ContainerNetworkInfo{{Network: "coolify", IpAddress: "10.0.0.2"}}
	f.Files = map[string][]byte{"coolify-proxy:/data/caddy/certificates": caddyStore(t)}
	s := &server{t: t, f: f}
	m.Redirect, m.Ask, m.Timing = s, s.ask, Timing{Ready: 30 * time.Millisecond, Drain: time.Second, Redirect: time.Minute, Retry: time.Millisecond}
	if _, err := m.Ensure(context.Background(), ensureOn(18080, 18443)); err != nil {
		t.Fatal(err)
	}
	return m, f, s
}

func takeoverRequest(giveBack bool, http, https uint32) *agentv1.ProxyEnsure {
	r := ensureOn(http, https)
	r.Config = []byte(fmt.Sprintf("on: %d\n", http))
	r.Takeover = &agentv1.ProxyTakeover{Platform: "coolify", GiveBack: giveBack, Sites: []*agentv1.ProxySite{{Host: "one.test", Https: true}}}
	return r
}

func (s *server) expect(t *testing.T, states ...string) {
	t.Helper()
	if got := append(s.states, s.snapshot()); !slices.Equal(got, states) {
		t.Fatalf("what ran when the redirection began, ended, and at last:\n got %q\nwant %q", got, states)
	}
}

func TestPortsChangeHandsWhileTheInterimProxyServes(t *testing.T) {
	m, f, s := takeoverServer(t)
	res, err := m.Ensure(context.Background(), takeoverRequest(false, 80, 443))
	if err != nil {
		t.Fatal(err)
	}
	if got := res.GetCertificatesImported(); !slices.Equal(got, []string{"one.test", "two.test"}) {
		t.Fatalf("imported %v", got)
	}
	s.expect(t, "aethera-traefik:18080 coolify-proxy:80 interim", "aethera-traefik:80 interim", "aethera-traefik:80")
	if _, ok := f.Containers["coolify"]; !ok {
		t.Fatal("the other proxy has to be kept for the way back")
	}
	for _, c := range f.Created {
		if c.GetName() == interimName && (c.GetPorts()[0].GetHostIp() != "127.0.0.1" || c.GetRestartPolicy() != nil) {
			t.Fatalf("interim proxy %v", c)
		}
	}

	// Again, as a job that is taken up after a crash does, and as the next deployment does: nothing happens.
	n := len(f.Created)
	if _, err := m.Ensure(context.Background(), takeoverRequest(false, 80, 443)); err != nil || len(f.Created) != n {
		t.Fatalf("err %v, %d containers created", err, len(f.Created)-n)
	}

	s.states, s.ends = nil, 0
	if _, err := m.Ensure(context.Background(), takeoverRequest(true, 18080, 18443)); err != nil {
		t.Fatal(err)
	}
	s.expect(t, "aethera-traefik:80 interim", "aethera-traefik:18080 coolify-proxy:80 interim", "aethera-traefik:18080 coolify-proxy:80")
}

func TestASiteThatDoesNotWorkMovesNobody(t *testing.T) {
	m, _, s := takeoverServer(t)
	s.fails = interimName
	_, err := m.Ensure(context.Background(), takeoverRequest(false, 80, 443))
	if err == nil || !strings.Contains(err.Error(), "nothing was changed") || !strings.Contains(err.Error(), "https://one.test/ answered 200 and now 404") {
		t.Fatalf("err = %v", err)
	}
	s.expect(t, "aethera-traefik:18080 coolify-proxy:80") // never redirected
}

func TestAFailureAfterTheSwitchBringsTheOldProxyBackFirst(t *testing.T) {
	m, _, s := takeoverServer(t)
	s.fails = ContainerName
	_, err := m.Ensure(context.Background(), takeoverRequest(false, 80, 443))
	if err == nil || !strings.Contains(err.Error(), "has the ports again") {
		t.Fatalf("err = %v", err)
	}
	s.expect(t, "aethera-traefik:18080 coolify-proxy:80 interim", "aethera-traefik:18080 coolify-proxy:80 interim", "aethera-traefik:18080 coolify-proxy:80")
	if c, err := m.saved(); err != nil || string(c.config) != "a: 1\n" {
		t.Fatalf("configuration %q, %v", c.config, err)
	}
}

func TestATakeoverIsRefusedWhenItCannotWork(t *testing.T) {
	m, f, _ := takeoverServer(t)
	r := takeoverRequest(false, 80, 443)
	r.Takeover.Platform = "../etc"
	if _, err := m.Ensure(context.Background(), r); err == nil {
		t.Fatal("an unknown platform was accepted")
	}
	if _, err := m.Ensure(context.Background(), takeoverRequest(true, 80, 443)); err == nil {
		t.Fatal("ports were given back to a proxy that has them")
	}
	f.Containers["nginx"] = &agentv1.ContainerInfo{Id: "nginx", Name: "nginx", State: agentv1.ContainerState_CONTAINER_STATE_RUNNING, Ports: []*agentv1.PortMapping{{ContainerPort: 443, HostPort: 443}}}
	f.Containers["coolify"].Ports = f.Containers["coolify"].Ports[:1]
	if _, err := m.Ensure(context.Background(), takeoverRequest(false, 80, 443)); err == nil || !strings.Contains(err.Error(), "nginx") {
		t.Fatalf("err = %v, want one that names nginx", err)
	}
	m.Redirect = nil
	delete(f.Containers, "nginx")
	if _, err := m.Ensure(context.Background(), takeoverRequest(false, 80, 443)); err == nil {
		t.Fatal("a takeover without a redirection would refuse visitors")
	}
}

func TestCertificatesAreListedWithoutKeysAndMergedIntoTheStore(t *testing.T) {
	m, f, _ := takeoverServer(t)
	res, err := m.Certificates(context.Background(), &agentv1.ProxyCertificates{Platform: "coolify"})
	if err != nil || len(res.GetCertificates()) != 2 {
		t.Fatalf("%v, %v", res, err)
	}
	one := res.GetCertificates()[0]
	if left := time.Until(one.GetNotAfter().AsTime()); one.GetNames()[0] != "one.test" || left < 59*24*time.Hour {
		t.Fatalf("%v: want the one of the two that lasts longer", one)
	}
	if strings.Contains(res.String(), "PRIVATE") {
		t.Fatal("a key left the server")
	}

	certs, err := m.readCertificates(context.Background(), otherPlatform{container: "coolify-proxy", certificates: "/data/caddy/certificates"})
	if err != nil {
		t.Fatal(err)
	}
	// The store has an account, another resolver, a longer one.test and a shorter two.test.
	longer, longerKey := testCertificate(t, 80, "one.test")
	shorter, shorterKey := testCertificate(t, 5, "two.test")
	enc := func(b []byte) string { j, _ := json.Marshal(b); return string(j) }
	current := fmt.Sprintf(`{"other":{"Account":null,"Certificates":null},"letsencrypt":{"Account":{"Email":"a@b.test"},"Certificates":[
		{"domain":{"main":"one.test"},"certificate":%s,"key":%s,"Store":"default"},{"domain":{"main":"two.test"},"certificate":%s,"key":%s,"Store":"default"}]}}`,
		enc(longer), enc(longerKey), enc(shorter), enc(shorterKey))
	merged, names, err := mergeStore([]byte(current), certs)
	if err != nil || !slices.Equal(names, []string{"two.test"}) {
		t.Fatalf("%v, %v", names, err)
	}
	var store map[string]*acmeStore
	if err := json.Unmarshal(merged, &store); err != nil {
		t.Fatal(err)
	}
	le := store["letsencrypt"]
	if store["other"] == nil || !strings.Contains(string(le.Account), "a@b.test") || len(le.Certificates) != 2 || !bytes.Equal(le.Certificates[0].Certificate, longer) || bytes.Equal(le.Certificates[1].Certificate, shorter) {
		t.Fatalf("%s", merged)
	}
	if _, _, err := mergeStore([]byte("{broken"), certs); err == nil {
		t.Fatal("a store that cannot be read must not be overwritten")
	}

	delete(f.Files, "coolify-proxy:/data/caddy/certificates")
	if res, err := m.Certificates(context.Background(), &agentv1.ProxyCertificates{Platform: "coolify"}); err != nil || len(res.GetCertificates()) != 0 {
		t.Fatalf("a proxy without certificates: %v, %v", res, err)
	}
}
