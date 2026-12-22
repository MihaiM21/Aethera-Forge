package mesh

import (
	"context"
	"encoding/json"
	"net"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
)

func newPersistedManager(t *testing.T) (*Manager, *fakeBackend) {
	t.Helper()
	dir := t.TempDir()
	fb := &fakeBackend{}
	return &Manager{
		KeyPath:    filepath.Join(dir, "mesh.key"),
		ConfigPath: filepath.Join(dir, "state", "mesh.json"),
		Backend:    fb,
		ResolveEndpoint: func(s string) (*net.UDPAddr, error) {
			return net.ResolveUDPAddr("udp", "203.0.113.5:51820")
		},
	}, fb
}

func TestPersistWritesConfigWithoutPrivateKeyAndRestores(t *testing.T) {
	m, fb := newPersistedManager(t)
	p := peer(t, "10.210.0.4/32")
	st, err := m.Apply(context.Background(), applyReq(t, p))
	if err != nil {
		t.Fatal(err)
	}
	privBytes, err := os.ReadFile(m.KeyPath)
	if err != nil {
		t.Fatal(err)
	}
	priv := strings.TrimSpace(string(privBytes))

	cfgBytes, err := os.ReadFile(m.ConfigPath)
	if err != nil {
		t.Fatalf("mesh.json not written: %v", err)
	}
	if strings.Contains(string(cfgBytes), priv) {
		t.Fatal("private key must never appear in mesh.json")
	}
	if runtime.GOOS != "windows" {
		if fi, err := os.Stat(m.ConfigPath); err != nil || fi.Mode().Perm() != 0o600 {
			t.Fatalf("mesh.json mode = %v err = %v, want 0600", fi.Mode().Perm(), err)
		}
	}
	var saved map[string]any
	if err := json.Unmarshal(cfgBytes, &saved); err != nil {
		t.Fatalf("mesh.json invalid json: %v", err)
	}
	if _, hasPriv := saved["private_key"]; hasPriv {
		t.Fatal("mesh.json must not contain private_key field")
	}

	// Simulate reboot: fresh fake backend with no interface yet.
	fb2 := &fakeBackend{}
	m2 := &Manager{
		KeyPath:    m.KeyPath,
		ConfigPath: m.ConfigPath,
		Backend:    fb2,
		ResolveEndpoint: func(s string) (*net.UDPAddr, error) {
			return net.ResolveUDPAddr("udp", "203.0.113.5:51820")
		},
	}
	restored, err := m2.Restore()
	if err != nil || !restored {
		t.Fatalf("Restore() = (%v, %v), want (true, nil)", restored, err)
	}
	if len(fb2.applied) != 1 || fb2.applied[0].PrivateKey.PublicKey().String() != st.PublicKey || len(fb2.applied[0].Peers) != 1 {
		t.Fatalf("restored config = %+v", fb2.applied)
	}

	// Remove deletes mesh.json and keeps mesh.key.
	if err := m2.Remove(context.Background(), nil); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(m.ConfigPath); !os.IsNotExist(err) {
		t.Fatalf("mesh.json still exists after Remove: %v", err)
	}
	if _, err := os.Stat(m.KeyPath); err != nil {
		t.Fatalf("mesh.key must survive Remove: %v", err)
	}
	_ = fb
}

func TestRestoreMissingConfigReturnsFalseNil(t *testing.T) {
	m, fb := newPersistedManager(t)
	restored, err := m.Restore()
	if err != nil || restored {
		t.Fatalf("Restore() = (%v, %v), want (false, nil)", restored, err)
	}
	if len(fb.applied) != 0 {
		t.Fatal("backend Apply must not be called when mesh.json is missing")
	}
}

func TestRestoreMissingKeyFailsWithoutCreatingKey(t *testing.T) {
	m, _ := newPersistedManager(t)
	if _, err := m.Apply(context.Background(), applyReq(t, peer(t, "10.210.0.4/32"))); err != nil {
		t.Fatal(err)
	}
	if err := os.Remove(m.KeyPath); err != nil {
		t.Fatal(err)
	}
	fb2 := &fakeBackend{}
	m2 := &Manager{KeyPath: m.KeyPath, ConfigPath: m.ConfigPath, Backend: fb2}
	restored, err := m2.Restore()
	if err == nil || restored {
		t.Fatalf("Restore() without key = (%v, %v), want (false, err)", restored, err)
	}
	if _, statErr := os.Stat(m.KeyPath); !os.IsNotExist(statErr) {
		t.Fatalf("Restore must not generate a new key: %v", statErr)
	}
	if len(fb2.applied) != 0 {
		t.Fatal("backend Apply must not run without key")
	}
}

func TestRestoreRejectsUnknownFields(t *testing.T) {
	m, fb := newPersistedManager(t)
	if err := os.MkdirAll(filepath.Dir(m.ConfigPath), 0o700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(m.ConfigPath, []byte(`{"interface_name":"aethera0","private_key":"nope"}`), 0o600); err != nil {
		t.Fatal(err)
	}
	restored, err := m.Restore()
	if err == nil || restored || len(fb.applied) != 0 {
		t.Fatalf("Restore() with unknown field = (%v, %v), applied=%d", restored, err, len(fb.applied))
	}
}
