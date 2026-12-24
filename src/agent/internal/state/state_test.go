package state

import (
	"errors"
	"os"
	"path/filepath"
	"reflect"
	"runtime"
	"testing"
	"time"
)

func TestIdentityRoundTripAndMissing(t *testing.T) {
	d := Dir(filepath.Join(t.TempDir(), "aethera"))
	if _, err := d.LoadIdentity(); !errors.Is(err, ErrNotEnrolled) {
		t.Fatalf("err = %v", err)
	}
	want := &Identity{
		ServerID: "s1", Endpoint: "cp:9443", Endpoints: []string{"cp:9443", "cp2:9443"}, KeepEndpoint: true,
		CAFingerprint: "ab", NotAfter: time.Now().UTC().Truncate(time.Second), RenewBefore: time.Hour,
	}
	if err := d.SaveIdentity(want); err != nil {
		t.Fatal(err)
	}
	got, err := d.LoadIdentity()
	if err != nil || got.ServerID != "s1" || got.Endpoint != "cp:9443" || !got.KeepEndpoint ||
		!reflect.DeepEqual(got.Endpoints, want.Endpoints) || !got.NotAfter.Equal(want.NotAfter) || got.RenewBefore != time.Hour {
		t.Fatalf("got %+v err %v", got, err)
	}
	if wantMesh := filepath.Join(d.StatePath(), "mesh.json"); d.MeshConfigPath() != wantMesh {
		t.Fatalf("MeshConfigPath() = %q, want %q", d.MeshConfigPath(), wantMesh)
	}
}

func TestIdentityActiveEndpoints(t *testing.T) {
	cases := []struct {
		name string
		id   *Identity
		want []string
	}{
		{"nil", nil, nil},
		{"fallback to endpoint", &Identity{Endpoint: "cp1:9443"}, []string{"cp1:9443"}},
		{"dedupes and drops empty", &Identity{Endpoint: "cp1:9443", Endpoints: []string{"cp1:9443", "", "  ", "cp2:9443", "cp1:9443"}}, []string{"cp1:9443", "cp2:9443"}},
		{"preserves endpoint when omitted from list", &Identity{Endpoint: "cp1:9443", Endpoints: []string{"cp2:9443", "cp3:9443"}}, []string{"cp2:9443", "cp3:9443", "cp1:9443"}},
		{"empty endpoints and endpoint", &Identity{}, nil},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			if got := tc.id.ActiveEndpoints(); !reflect.DeepEqual(got, tc.want) {
				t.Fatalf("ActiveEndpoints() = %v, want %v", got, tc.want)
			}
		})
	}
}

func TestIncompleteIdentityIsRejected(t *testing.T) {
	d := Dir(t.TempDir())
	if err := os.WriteFile(d.IdentityPath(), []byte(`{"server_id":""}`), 0o600); err != nil {
		t.Fatal(err)
	}
	if _, err := d.LoadIdentity(); err == nil {
		t.Fatal("incomplete identity accepted")
	}
}

func TestWriteFileAtomicSetsModeAndReplaces(t *testing.T) {
	p := filepath.Join(t.TempDir(), "sub", "f")
	if err := WriteFileAtomic(p, []byte("one"), 0o600); err != nil {
		t.Fatal(err)
	}
	if err := WriteFileAtomic(p, []byte("two"), 0o600); err != nil {
		t.Fatal(err)
	}
	b, _ := os.ReadFile(p)
	st, _ := os.Stat(p)
	if string(b) != "two" || (runtime.GOOS != "windows" && st.Mode().Perm() != 0o600) {
		t.Fatalf("content %q mode %v", b, st.Mode().Perm())
	}
	entries, _ := os.ReadDir(filepath.Dir(p))
	if len(entries) != 1 {
		t.Fatalf("temp files left behind: %v", entries)
	}
}

func TestEnsureCreatesPrivateTree(t *testing.T) {
	d := Dir(filepath.Join(t.TempDir(), "aethera"))
	if err := d.Ensure(); err != nil {
		t.Fatal(err)
	}
	for _, p := range []string{string(d), d.StatePath(), d.ProjectsPath()} {
		st, err := os.Stat(p)
		if err != nil || !st.IsDir() || (runtime.GOOS != "windows" && st.Mode().Perm()&0o077 != 0) {
			t.Errorf("%s: %v %v", p, st, err)
		}
	}
}
