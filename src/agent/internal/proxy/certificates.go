package proxy

import (
	"archive/tar"
	"bytes"
	"context"
	"crypto/tls"
	"crypto/x509"
	"encoding/json"
	"encoding/pem"
	"errors"
	"fmt"
	"io"
	"path"
	"slices"
	"strings"
	"time"

	agentv1 "github.com/mihaim21/aethera-forge/agent/gen/aethera/agent/v1"
	"github.com/mihaim21/aethera-forge/agent/internal/docker"
	"google.golang.org/protobuf/types/known/timestamppb"
)

// otherPlatform is a platform whose proxy can hand its ports and certificates over. The list is closed: neither a container nor a path comes from
// a command.
type otherPlatform struct {
	container string
	// certificates is where Caddy keeps <issuer>/<host>/<host>.crt and .key.
	certificates string
}

func platformOf(name string) (otherPlatform, error) {
	if name == "coolify" {
		return otherPlatform{container: "coolify-proxy", certificates: "/data/caddy/certificates"}, nil
	}
	return otherPlatform{}, fmt.Errorf("%w: unknown platform %q", docker.ErrInvalid, name)
}

// certResolver is the certificate resolver of the rendered configuration, whose store is acmeFile (TraefikProxyProvider in the control plane).
const (
	certResolver = "letsencrypt"
	acmeDir      = "/acme"
	acmeFile     = "acme.json"
)

// certificate is one of the other proxy, with its private key: it is only ever written into this proxy's own store.
type certificate struct {
	names      []string
	issuer     string
	notAfter   time.Time
	chain, key []byte // PEM
}

// Certificates lists what the other platform's proxy holds, without the keys.
func (m *Manager) Certificates(ctx context.Context, req *agentv1.ProxyCertificates) (*agentv1.ProxyCertificatesResult, error) {
	p, err := platformOf(req.GetPlatform())
	if err != nil {
		return nil, err
	}
	certs, err := m.readCertificates(ctx, p)
	if err != nil {
		return nil, err
	}
	res := &agentv1.ProxyCertificatesResult{}
	for _, c := range certs {
		res.Certificates = append(res.Certificates, &agentv1.ProxyCertificate{Names: c.names, Issuer: c.issuer, NotAfter: timestamppb.New(c.notAfter)})
	}
	return res, nil
}

// readCertificates reads Caddy's store out of its container, which need not run. Expired ones and those of Caddy's own authority are left out.
func (m *Manager) readCertificates(ctx context.Context, p otherPlatform) ([]certificate, error) {
	r, err := m.Docker.ContainerCopyFrom(ctx, p.container, p.certificates)
	if errors.Is(err, docker.ErrNotFound) {
		return nil, nil // it never had one
	}
	if err != nil {
		return nil, err
	}
	defer r.Close()
	return parseCaddyStore(io.LimitReader(r, 64<<20), time.Now())
}

func parseCaddyStore(r io.Reader, now time.Time) ([]certificate, error) {
	files := map[string][]byte{}
	for t := tar.NewReader(r); ; {
		h, err := t.Next()
		if errors.Is(err, io.EOF) {
			break
		}
		if err != nil {
			return nil, fmt.Errorf("reading the certificates: %w", err)
		}
		if ext := path.Ext(h.Name); h.Typeflag == tar.TypeReg && (ext == ".crt" || ext == ".key") && h.Size < 1<<20 {
			if files[h.Name], err = io.ReadAll(t); err != nil {
				return nil, fmt.Errorf("reading the certificates: %w", err)
			}
		}
	}

	best := map[string]certificate{} // of several issuers, the one that lasts longest
	for name, chain := range files {
		base, isCert := strings.CutSuffix(name, ".crt")
		key, hasKey := files[base+".key"]
		// certificates/<issuer>/<host>/<host>.crt
		parts := strings.Split(name, "/")
		if !isCert || !hasKey || len(parts) < 4 || parts[len(parts)-3] == "local" {
			continue
		}
		pair, err := tls.X509KeyPair(chain, key)
		if err != nil {
			continue
		}
		leaf, err := x509.ParseCertificate(pair.Certificate[0])
		if err != nil || len(leaf.DNSNames) == 0 || !leaf.NotAfter.After(now) {
			continue
		}
		c := certificate{names: slices.Clone(leaf.DNSNames), issuer: leaf.Issuer.String(), notAfter: leaf.NotAfter, chain: chain, key: key}
		id := strings.Join(slices.Sorted(slices.Values(c.names)), ",")
		if have, ok := best[id]; !ok || c.notAfter.After(have.notAfter) {
			best[id] = c
		}
	}
	out := make([]certificate, 0, len(best))
	for _, c := range best {
		out = append(out, c)
	}
	slices.SortFunc(out, func(a, b certificate) int { return strings.Compare(a.names[0], b.names[0]) })
	return out, nil
}

// Traefik's certificate store: resolver name -> account and certificates. Only what is needed is looked into.
type acmeStore struct {
	Account      json.RawMessage
	Certificates []acmeCertificate
}

type acmeCertificate struct {
	Domain struct {
		Main string   `json:"main"`
		SANs []string `json:"sans,omitempty"`
	} `json:"domain"`
	Certificate []byte `json:"certificate"`
	Key         []byte `json:"key"`
	Store       string
}

// mergeStore adds certs to a store, without replacing one that lasts longer. Traefik renews them like its own, 30 days before they end.
func mergeStore(current []byte, certs []certificate) (merged []byte, names []string, err error) {
	store := map[string]*acmeStore{}
	if len(bytes.TrimSpace(current)) > 0 {
		if err := json.Unmarshal(current, &store); err != nil {
			return nil, nil, fmt.Errorf("the proxy's certificate store cannot be read: %w", err)
		}
	}
	r := store[certResolver]
	if r == nil {
		r = &acmeStore{}
		store[certResolver] = r
	}
	if r.Account == nil {
		r.Account = json.RawMessage("null")
	}
	for _, c := range certs {
		at := slices.IndexFunc(r.Certificates, func(have acmeCertificate) bool {
			return have.Domain.Main == c.names[0] && slices.Equal(have.Domain.SANs, nilIfEmpty(c.names[1:]))
		})
		if at >= 0 && !notAfter(r.Certificates[at].Certificate).Before(c.notAfter) {
			continue
		}
		n := acmeCertificate{Certificate: c.chain, Key: c.key, Store: "default"}
		n.Domain.Main, n.Domain.SANs = c.names[0], nilIfEmpty(c.names[1:])
		if at >= 0 {
			r.Certificates[at] = n
		} else {
			r.Certificates = append(r.Certificates, n)
		}
		names = append(names, c.names...)
	}
	merged, err = json.MarshalIndent(store, "", "  ")
	return merged, names, err
}

func nilIfEmpty(s []string) []string {
	if len(s) == 0 {
		return nil
	}
	return s
}

// notAfter of the first certificate of a PEM chain; the zero time when there is none.
func notAfter(chain []byte) time.Time {
	b, _ := pem.Decode(chain)
	if b == nil {
		return time.Time{}
	}
	c, err := x509.ParseCertificate(b.Bytes)
	if err != nil {
		return time.Time{}
	}
	return c.NotAfter
}

// importCertificates puts the other proxy's certificates into the store of a proxy container that was created and not started yet.
func (m *Manager) importCertificates(ctx context.Context, container string, certs []certificate) ([]string, error) {
	if len(certs) == 0 {
		return nil, nil
	}
	var current []byte
	r, err := m.Docker.ContainerCopyFrom(ctx, container, acmeDir+"/"+acmeFile)
	switch {
	case err == nil:
		current, err = firstFile(r)
		r.Close()
		if err != nil {
			return nil, err
		}
	case !errors.Is(err, docker.ErrNotFound):
		return nil, err
	}
	merged, names, err := mergeStore(current, certs)
	if err != nil || len(names) == 0 {
		return nil, err
	}
	var buf bytes.Buffer
	t := tar.NewWriter(&buf)
	// Traefik refuses a store that others can read.
	if err := t.WriteHeader(&tar.Header{Name: acmeFile, Mode: 0o600, Size: int64(len(merged)), Typeflag: tar.TypeReg, ModTime: time.Now()}); err != nil {
		return nil, err
	}
	if _, err := t.Write(merged); err != nil {
		return nil, err
	}
	if err := t.Close(); err != nil {
		return nil, err
	}
	return names, m.Docker.ContainerCopyTo(ctx, container, acmeDir, &buf)
}

func firstFile(r io.Reader) ([]byte, error) {
	t := tar.NewReader(io.LimitReader(r, 64<<20))
	for {
		h, err := t.Next()
		if err != nil {
			return nil, fmt.Errorf("reading the proxy's certificate store: %w", err)
		}
		if h.Typeflag == tar.TypeReg {
			return io.ReadAll(t)
		}
	}
}
