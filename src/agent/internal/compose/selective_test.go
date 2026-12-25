package compose

import (
	"bytes"
	"context"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"

	agentv1 "github.com/mihaim21/aethera-forge/agent/gen/aethera/agent/v1"
	"github.com/mihaim21/aethera-forge/agent/internal/build"
)

func subcmdCalls(calls []build.Cmd, sub string) []build.Cmd {
	var out []build.Cmd
	for _, c := range calls {
		if has(c.Args, sub) {
			out = append(out, c)
		}
	}
	return out
}

func TestSelectiveFirstDeployWritesHashesAndSecondSkipsUnchanged(t *testing.T) {
	dir := t.TempDir()
	r := &recorder{
		config: `{"services":{"web":{"image":"nginx:1.27"},"db":{"image":"postgres:17"}},"networks":{"default":{}}}`,
		psOut: `{"ID":"c1","Name":"app-web-1","Image":"nginx:1.27","Service":"web","State":"running","Health":"healthy"}` + "\n" +
			`{"ID":"c2","Name":"app-db-1","Image":"postgres:17","Service":"db","State":"running","Health":""}` + "\n",
	}
	svc := &Service{Runner: r, Dir: dir, Binds: denyBinds{}}
	p := &agentv1.ComposeProject{
		ProjectName: "app",
		ComposeFile: "services:\n  web:\n    image: nginx:1.27\n  db:\n    image: postgres:17\n",
	}
	var out bytes.Buffer
	if _, err := svc.Up(context.Background(), p, UpOptions{Selective: true, Build: true}, &out, &bytes.Buffer{}); err != nil {
		t.Fatal(err)
	}
	hp := hashesPath(filepath.Join(dir, "app"))
	if _, err := os.Stat(hp); err != nil {
		t.Fatalf("hash file not created: %v", err)
	}
	if runtime.GOOS != "windows" {
		if fi, _ := os.Stat(hp); fi.Mode().Perm() != 0o600 {
			t.Fatalf("hash file mode = %v, want 0600", fi.Mode().Perm())
		}
	}
	if len(subcmdCalls(r.calls, "up")) != 1 {
		t.Fatalf("first deploy up calls = %d, want 1", len(subcmdCalls(r.calls, "up")))
	}

	// Second deploy with identical config and all services running skips up and build.
	r.calls = nil
	out.Reset()
	if _, err := svc.Up(context.Background(), p, UpOptions{Selective: true, Build: true}, &out, &bytes.Buffer{}); err != nil {
		t.Fatal(err)
	}
	if len(subcmdCalls(r.calls, "up")) != 0 || len(subcmdCalls(r.calls, "build")) != 0 {
		t.Fatalf("unchanged selective deploy ran commands: %+v", r.calls)
	}
	if !strings.Contains(out.String(), "all services unchanged and running") {
		t.Fatalf("expected skip log, got %q", out.String())
	}
}

func TestSelectiveSingleServiceChangeAndBuildContext(t *testing.T) {
	dir := t.TempDir()
	projDir := filepath.Join(dir, "app")
	apiCtx := filepath.Join(projDir, "api")
	if err := os.MkdirAll(filepath.Join(apiCtx, ".git"), 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(apiCtx, "main.go"), []byte("v1"), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(apiCtx, ".git", "index"), []byte("g1"), 0o644); err != nil {
		t.Fatal(err)
	}
	webCtx := filepath.Join(projDir, "web")
	if err := os.MkdirAll(webCtx, 0o755); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(webCtx, "index.html"), []byte("v1"), 0o644); err != nil {
		t.Fatal(err)
	}

	r := &recorder{
		config: `{"services":{"api":{"build":{"context":"` + filepath.ToSlash(apiCtx) + `"}},"web":{"build":{"context":"` + filepath.ToSlash(webCtx) + `"}},"db":{"image":"postgres:17"}}}`,
		psOut: `{"ID":"c1","Name":"app-api-1","Service":"api","State":"running","Health":""}` + "\n" +
			`{"ID":"c2","Name":"app-web-1","Service":"web","State":"running","Health":""}` + "\n" +
			`{"ID":"c3","Name":"app-db-1","Service":"db","State":"running","Health":""}` + "\n",
	}
	svc := &Service{Runner: r, Dir: dir, Binds: denyBinds{}}
	p := &agentv1.ComposeProject{
		ProjectName: "app",
		ComposeFile: "services:\n  api:\n    build: ./api\n  web:\n    build: ./web\n  db:\n    image: postgres:17\n",
	}
	if _, err := svc.Up(context.Background(), p, UpOptions{Selective: true, Build: true}, &bytes.Buffer{}, &bytes.Buffer{}); err != nil {
		t.Fatal(err)
	}

	// Changing only .git inside api's build context must be ignored.
	if err := os.WriteFile(filepath.Join(apiCtx, ".git", "index"), []byte("g2"), 0o644); err != nil {
		t.Fatal(err)
	}
	r.calls = nil
	if _, err := svc.Up(context.Background(), p, UpOptions{Selective: true, Build: true}, &bytes.Buffer{}, &bytes.Buffer{}); err != nil {
		t.Fatal(err)
	}
	if len(subcmdCalls(r.calls, "up")) != 0 {
		t.Fatalf(".git change should be ignored, got up calls: %+v", subcmdCalls(r.calls, "up"))
	}

	// Changing a source file in api only rebuilds and restarts api with --no-deps.
	if err := os.WriteFile(filepath.Join(apiCtx, "main.go"), []byte("v2"), 0o644); err != nil {
		t.Fatal(err)
	}
	r.calls = nil
	var out bytes.Buffer
	if _, err := svc.Up(context.Background(), p, UpOptions{
		Selective: true, Build: true, RemoveOrphans: true, Wait: true, WaitTimeout: 30 * time.Second,
		PullPolicy: agentv1.ComposePullPolicy_COMPOSE_PULL_POLICY_MISSING,
	}, &out, &bytes.Buffer{}); err != nil {
		t.Fatal(err)
	}
	builds := subcmdCalls(r.calls, "build")
	ups := subcmdCalls(r.calls, "up")
	if len(builds) != 1 || len(ups) != 1 {
		t.Fatalf("builds=%d ups=%d, want 1 and 1", len(builds), len(ups))
	}
	buildArgs := strings.Join(builds[0].Args, " ")
	if !strings.HasSuffix(buildArgs, " api") || strings.Contains(buildArgs, " web") {
		t.Fatalf("build args = %q, want only api", buildArgs)
	}
	upArgs := strings.Join(ups[0].Args, " ")
	// The pull policy applies when the containers are created; up then starts exactly those.
	if create := strings.Join(lastCall(r, "create").Args, " "); !strings.Contains(create, "--pull missing") || !strings.HasSuffix(create, " api") {
		t.Errorf("create args = %q", create)
	}
	for _, want := range []string{"up -d --no-deps", "--pull never", "--wait --wait-timeout 30"} {
		if !strings.Contains(upArgs, want) {
			t.Errorf("up args missing %q: %s", want, upArgs)
		}
	}
	if strings.Contains(upArgs, "--remove-orphans") {
		t.Errorf("partial selective up must omit --remove-orphans: %s", upArgs)
	}
	if !strings.HasSuffix(upArgs, " api") || strings.Contains(upArgs, " db") || strings.Contains(upArgs, " web") {
		t.Errorf("up args = %q, want only api", upArgs)
	}
	if !strings.Contains(out.String(), "unchanged services kept running: db, web; updating: api") {
		t.Errorf("unexpected log: %q", out.String())
	}
}

func TestSelectiveDependsOnPropagatesTransitively(t *testing.T) {
	dir := t.TempDir()
	r := &recorder{
		config: `{"services":{` +
			`"db":{"image":"postgres:16"},` +
			`"api":{"image":"api:1","depends_on":{"db":{"condition":"service_started"}}},` +
			`"web":{"image":"web:1","depends_on":["api"]},` +
			`"worker":{"image":"worker:1"}}}`,
		psOut: `{"ID":"1","Service":"db","State":"running"}` + "\n" +
			`{"ID":"2","Service":"api","State":"running"}` + "\n" +
			`{"ID":"3","Service":"web","State":"running"}` + "\n" +
			`{"ID":"4","Service":"worker","State":"running"}` + "\n",
	}
	svc := &Service{Runner: r, Dir: dir, Binds: denyBinds{}}
	p := &agentv1.ComposeProject{ProjectName: "app", ComposeFile: "services: {}\n"}
	if _, err := svc.Up(context.Background(), p, UpOptions{Selective: true}, &bytes.Buffer{}, &bytes.Buffer{}); err != nil {
		t.Fatal(err)
	}

	// Changing db must propagate to api and web, keeping worker running.
	r.config = strings.Replace(r.config, "postgres:16", "postgres:17", 1)
	r.calls = nil
	if _, err := svc.Up(context.Background(), p, UpOptions{Selective: true}, &bytes.Buffer{}, &bytes.Buffer{}); err != nil {
		t.Fatal(err)
	}
	ups := subcmdCalls(r.calls, "up")
	if len(ups) != 1 {
		t.Fatalf("ups = %d, want 1", len(ups))
	}
	upArgs := strings.Join(ups[0].Args, " ")
	if !strings.HasSuffix(upArgs, " api db web") || strings.Contains(upArgs, "--no-deps") {
		t.Fatalf("up args = %q, want up -d without --no-deps ... api db web", upArgs)
	}
}

func TestSelectiveFallbacksAndDownRemovesHashFile(t *testing.T) {
	dir := t.TempDir()
	r := &recorder{
		config: `{"services":{"web":{"image":"nginx:1.27"},"db":{"image":"postgres:17"}},"networks":{"app":{"driver":"bridge"}},"x-meta":{"v":1}}`,
		psOut: `{"ID":"1","Service":"web","State":"running"}` + "\n" +
			`{"ID":"2","Service":"db","State":"running"}` + "\n",
	}
	svc := &Service{Runner: r, Dir: dir, Binds: denyBinds{}}
	p := &agentv1.ComposeProject{ProjectName: "app", ComposeFile: "services:\n  web:\n    image: nginx:1.27\n  db:\n    image: postgres:17\n"}
	if _, err := svc.Up(context.Background(), p, UpOptions{Selective: true}, &bytes.Buffer{}, &bytes.Buffer{}); err != nil {
		t.Fatal(err)
	}

	assertFull := func(name string, opts UpOptions) {
		t.Helper()
		r.calls = nil
		if _, err := svc.Up(context.Background(), p, opts, &bytes.Buffer{}, &bytes.Buffer{}); err != nil {
			t.Fatalf("%s: %v", name, err)
		}
		ups := subcmdCalls(r.calls, "up")
		if len(ups) != 1 {
			t.Fatalf("%s: ups=%d, want 1", name, len(ups))
		}
		if has(ups[0].Args, "--no-deps") {
			t.Fatalf("%s: expected full deploy without --no-deps, got %v", name, ups[0].Args)
		}
	}

	assertFull("force recreate", UpOptions{Selective: true, ForceRecreate: true, RemoveOrphans: true})
	assertFull("pull always", UpOptions{Selective: true, PullPolicy: agentv1.ComposePullPolicy_COMPOSE_PULL_POLICY_ALWAYS, RemoveOrphans: true})

	r.config = strings.Replace(r.config, `"x-meta":{"v":1}`, `"x-meta":{"v":2}`, 1)
	assertFull("top-level extension change", UpOptions{Selective: true, RemoveOrphans: true})

	r.config = strings.Replace(r.config, `"driver":"bridge"`, `"driver":"overlay"`, 1)
	assertFull("top-level network change", UpOptions{Selective: true, RemoveOrphans: true})

	// Unchanged db missing from ps causes db to be started with --no-deps while web stays running.
	r.psOut = `{"ID":"1","Service":"web","State":"running"}` + "\n"
	r.calls = nil
	if _, err := svc.Up(context.Background(), p, UpOptions{Selective: true}, &bytes.Buffer{}, &bytes.Buffer{}); err != nil {
		t.Fatal(err)
	}
	ups := subcmdCalls(r.calls, "up")
	if len(ups) != 1 || !strings.HasSuffix(strings.Join(ups[0].Args, " "), " db") || !has(ups[0].Args, "--no-deps") {
		t.Fatalf("missing unchanged service up args = %v", ups)
	}

	// Removed service triggers full deploy.
	r.psOut = `{"ID":"1","Service":"web","State":"running"}` + "\n" + `{"ID":"2","Service":"db","State":"running"}` + "\n"
	r.config = `{"services":{"web":{"image":"nginx:1.27"}},"networks":{"app":{"driver":"overlay"}},"x-meta":{"v":2}}`
	assertFull("removed service", UpOptions{Selective: true, RemoveOrphans: true})

	// Down deletes state.aethera-hashes.json.
	hp := hashesPath(filepath.Join(dir, "app"))
	if _, err := os.Stat(hp); err != nil {
		t.Fatalf("hash file missing before Down: %v", err)
	}
	if err := svc.Down(context.Background(), p, false, false, 0, &bytes.Buffer{}, &bytes.Buffer{}); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(hp); !os.IsNotExist(err) {
		t.Fatalf("hash file still exists after Down: %v", err)
	}
}
