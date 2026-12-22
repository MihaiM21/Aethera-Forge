package agent

import (
	"bytes"
	"context"
	"io"
	"log/slog"
	"reflect"
	"strings"
	"sync"
	"testing"
	"time"

	agentv1 "github.com/mihaim21/aethera-forge/agent/gen/aethera/agent/v1"
	"github.com/mihaim21/aethera-forge/agent/internal/config"
	"github.com/mihaim21/aethera-forge/agent/internal/docker/dockertest"
	"github.com/mihaim21/aethera-forge/agent/internal/events"
	"github.com/mihaim21/aethera-forge/agent/internal/state"
	"github.com/mihaim21/aethera-forge/agent/internal/transport"
)

type guardrailDocker struct {
	*dockertest.Fake
	mu         sync.Mutex
	cachePrune int
}

func (g *guardrailDocker) BuildCachePrune(context.Context) (int64, error) {
	g.mu.Lock()
	g.cachePrune++
	g.mu.Unlock()
	return 4096, nil
}

func (g *guardrailDocker) cachePruneCalls() int {
	g.mu.Lock()
	defer g.mu.Unlock()
	return g.cachePrune
}

func TestOnWelcomeEndpointsKeepAndPersist(t *testing.T) {
	t.Run("keep_endpoint ignores welcome endpoints", func(t *testing.T) {
		dir := state.Dir(t.TempDir())
		id := &state.Identity{
			ServerID: "srv-1", Endpoint: "127.0.0.1:9443", Endpoints: []string{"127.0.0.1:9443"},
			KeepEndpoint: true, CAFingerprint: "aa",
		}
		if err := dir.SaveIdentity(id); err != nil {
			t.Fatal(err)
		}
		a := &Agent{
			o:   Options{Dir: dir, Config: config.Default(), Now: time.Now, Collector: fakeCollector{}},
			log: slog.New(slog.NewTextHandler(io.Discard, nil)),
		}
		a.identity.Store(id)
		a.client = transport.New(transport.Options{Endpoint: id.Endpoint, Endpoints: id.ActiveEndpoints()})

		a.applyWelcomeEndpoints([]string{"cp1.example.com:9443", "cp2.example.com:9443"})
		got, err := dir.LoadIdentity()
		if err != nil {
			t.Fatal(err)
		}
		if got.Endpoint != "127.0.0.1:9443" || !reflect.DeepEqual(got.Endpoints, []string{"127.0.0.1:9443"}) {
			t.Fatalf("KeepEndpoint identity mutated: %+v", got)
		}
		if a.client.ActiveEndpoint() != "127.0.0.1:9443" {
			t.Fatalf("client endpoint mutated: %s", a.client.ActiveEndpoint())
		}
	})

	t.Run("non-keep sanitizes dedupes updates client and persists", func(t *testing.T) {
		dir := state.Dir(t.TempDir())
		id := &state.Identity{
			ServerID: "srv-1", Endpoint: "cp0.example.com:9443", Endpoints: []string{"cp0.example.com:9443"},
			KeepEndpoint: false, CAFingerprint: "aa",
		}
		if err := dir.SaveIdentity(id); err != nil {
			t.Fatal(err)
		}
		a := &Agent{
			o:   Options{Dir: dir, Config: config.Default(), Now: time.Now, Collector: fakeCollector{}},
			log: slog.New(slog.NewTextHandler(io.Discard, nil)),
		}
		a.identity.Store(id)
		a.client = transport.New(transport.Options{Endpoint: id.Endpoint, Endpoints: id.ActiveEndpoints()})

		a.applyWelcomeEndpoints([]string{
			"",
			"https://cp-bad.example.com:9443",
			"bad host:9443",
			"cp-space:9443\n",
			"no-port.example.com",
			":9443",
			"cp1.example.com:0",
			"cp1.example.com:99999",
			"cp1.example.com:abc",
			"cp1.example.com:9443/path",
			"cp1.example.com:9443",
			"cp2.example.com:9443",
			"cp1.example.com:9443",
			"[::1]:9443",
		})
		want := []string{"cp1.example.com:9443", "cp2.example.com:9443", "[::1]:9443"}
		got, err := dir.LoadIdentity()
		if err != nil {
			t.Fatal(err)
		}
		if got.Endpoint != want[0] || !reflect.DeepEqual(got.Endpoints, want) {
			t.Fatalf("persisted identity = %+v, want Endpoint=%q Endpoints=%v", got, want[0], want)
		}
		if !reflect.DeepEqual(a.identity.Load().Endpoints, want) {
			t.Fatalf("in-memory identity endpoints = %v, want %v", a.identity.Load().Endpoints, want)
		}
		if a.client.ActiveEndpoint() != want[0] {
			t.Fatalf("client active endpoint = %q, want %q", a.client.ActiveEndpoint(), want[0])
		}
	})
}

func TestDiskGuardrailPrunesSafelyRespectsCooldownAndBuffersOffline(t *testing.T) {
	now := time.Unix(1_700_000_000, 0)
	nowFn := func() time.Time { return now }

	fk := dockertest.New()
	gd := &guardrailDocker{Fake: fk}
	// Tagged image: must never be deleted.
	fk.Images["img-tagged"] = &agentv1.ImageInfo{Id: "img-tagged", RepoTags: []string{"nginx:latest"}, SizeBytes: 10000}
	// Unused dangling image (no tags): must be deleted.
	fk.Images["img-dangle-unused"] = &agentv1.ImageInfo{Id: "img-dangle-unused", RepoTags: nil, SizeBytes: 2048}
	// Unused dangling image (<none>:<none>): must be deleted.
	fk.Images["img-dangle-none"] = &agentv1.ImageInfo{Id: "img-dangle-none", RepoTags: []string{"<none>:<none>"}, SizeBytes: 1024}
	// Dangling image used by a stopped container: must never be deleted.
	fk.Images["img-dangle-used"] = &agentv1.ImageInfo{Id: "img-dangle-used", RepoTags: nil, SizeBytes: 512}
	fk.AddContainer(&agentv1.ContainerInfo{Id: "c-stopped", Name: "job", ImageId: "img-dangle-used", State: agentv1.ContainerState_CONTAINER_STATE_EXITED})
	fk.Volumes["vol-1"] = &agentv1.VolumeInfo{Name: "vol-1"}

	var logBuf bytes.Buffer
	cfg := config.Default()
	pct := 90.0
	cfg.Policy.DiskGuardrailPercent = &pct
	cfg.Policy.DiskGuardrailCooldownMinutes = 30
	cfg.Finalize()

	usage := 85.0
	a := &Agent{
		o: Options{
			Config: cfg,
			Docker: gd,
			Now:    nowFn,
			DiskUsageFn: func(context.Context, []string) []DiskSample {
				return []DiskSample{{Path: "/var/lib/docker", Percent: usage}}
			},
		},
		log:  slog.New(slog.NewTextHandler(&logBuf, nil)),
		ring: events.NewRing(0, 0, nowFn),
	}

	// Below threshold: no action.
	a.checkDiskGuardrail(context.Background())
	if gd.cachePruneCalls() != 0 || a.ring.Len() != 0 {
		t.Fatalf("below threshold triggered prune=%d events=%d", gd.cachePruneCalls(), a.ring.Len())
	}

	// Above threshold while disconnected: prunes dangling unused + build cache and buffers DISK_PRESSURE.
	usage = 93.5
	a.checkDiskGuardrail(context.Background())
	if gd.cachePruneCalls() != 1 {
		t.Fatalf("BuildCachePrune calls = %d, want 1", gd.cachePruneCalls())
	}
	if _, ok := fk.Images["img-dangle-unused"]; ok {
		t.Fatal("unused dangling image was not removed")
	}
	if _, ok := fk.Images["img-dangle-none"]; ok {
		t.Fatal("<none>:<none> dangling image was not removed")
	}
	if _, ok := fk.Images["img-tagged"]; !ok {
		t.Fatal("tagged image was removed")
	}
	if _, ok := fk.Images["img-dangle-used"]; !ok {
		t.Fatal("dangling image used by stopped container was removed")
	}
	if _, ok := fk.Volumes["vol-1"]; !ok {
		t.Fatal("volume was removed")
	}
	if _, ok := fk.Containers["c-stopped"]; !ok {
		t.Fatal("stopped container was removed")
	}
	for _, call := range fk.CallLog() {
		if strings.HasPrefix(call, "VolumeRemove") || strings.HasPrefix(call, "ContainerRemove") {
			t.Fatalf("guardrail called forbidden operation: %s", call)
		}
	}
	evs := a.ring.Drain()
	if len(evs) != 1 || evs[0].GetType() != agentv1.EventType_EVENT_TYPE_DISK_PRESSURE {
		t.Fatalf("buffered events = %v, want 1 DISK_PRESSURE", evs)
	}
	if !strings.Contains(evs[0].GetMessage(), "7168 bytes") { // 2048 + 1024 + 4096
		t.Fatalf("unexpected reclaimed bytes in message: %q", evs[0].GetMessage())
	}

	// Within cooldown: does not prune or emit again.
	now = now.Add(10 * time.Minute)
	a.checkDiskGuardrail(context.Background())
	if gd.cachePruneCalls() != 1 || a.ring.Len() != 0 {
		t.Fatalf("cooldown ignored: prune=%d events=%d", gd.cachePruneCalls(), a.ring.Len())
	}

	// After cooldown elapses: runs again.
	now = now.Add(25 * time.Minute)
	a.checkDiskGuardrail(context.Background())
	if gd.cachePruneCalls() != 2 || a.ring.Len() != 1 {
		t.Fatalf("after cooldown did not run: prune=%d events=%d", gd.cachePruneCalls(), a.ring.Len())
	}

	// Drop below threshold: logs recovery info.
	usage = 70.0
	a.checkDiskGuardrail(context.Background())
	if !strings.Contains(logBuf.String(), "back below guardrail threshold") {
		t.Fatalf("expected recovery log, got: %s", logBuf.String())
	}
}
