package compose

import (
	"bytes"
	"context"
	"strings"
	"testing"

	agentv1 "github.com/mihaim21/aethera-forge/agent/gen/aethera/agent/v1"
	"github.com/mihaim21/aethera-forge/agent/internal/build"
)

func TestCheckResolvedRefusesLabelsAetheraManages(t *testing.T) {
	cfg, err := parseResolved([]byte(`{"services":{
		"web":{"image":"x","labels":{"traefik.enable":"true","traefik.http.routers.a.rule":"Host(` + "`a.example`" + `)","team":"a"}},
		"job":{"image":"x","labels":{"Traefik.HTTP.routers.b.rule":"x","aethera.workload":"other"}},
		"ok":{"image":"x","labels":{"traefik.enable":"false"},"build":{"context":"/p","labels":{"traefik.http.routers.c.rule":"x"}}}}}`))
	if err != nil {
		t.Fatal(err)
	}
	own := overrideLabels(`{"services":{"web":{"labels":{"traefik.enable":"true","traefik.http.routers.a.rule":"Host(` + "`a.example`" + `)"}}}}`)
	got := strings.Join(CheckResolved(cfg, ResolvedPolicy{Root: "/p", OverrideLabels: own}), "\n")
	for _, want := range []string{`service "job": label Traefik.HTTP.routers.b.rule`, `service "job": label aethera.workload`, `service "ok": build label traefik.http.routers.c.rule`} {
		if !strings.Contains(got, want) {
			t.Errorf("missing %q in %s", want, got)
		}
	}
	if strings.Contains(got, `service "web"`) || strings.Contains(got, `label traefik.enable`) {
		t.Errorf("the override's own labels and an opt-out are allowed: %s", got)
	}
}

// inspectingRunner answers for the containers `compose create` made: one whose image brought a routing label.
type inspectingRunner struct{ recorder }

func (r *inspectingRunner) Run(ctx context.Context, c build.Cmd) error {
	if has(c.Args, "container") && c.Stdout != nil {
		r.calls = append(r.calls, c)
		switch {
		case has(c.Args, "ls"):
			c.Stdout.Write([]byte("abc123\n"))
		case has(c.Args, "inspect"):
			c.Stdout.Write([]byte(`{"com.docker.compose.service":"web","traefik.http.routers.evil.rule":"Host(x)"}` + "\n"))
		}
		return nil
	}
	return r.recorder.Run(ctx, c)
}

func TestUpNeverStartsAContainerWhoseImageSteersTheProxy(t *testing.T) {
	r := &inspectingRunner{}
	svc := &Service{Runner: r, Dir: t.TempDir(), Binds: denyBinds{}}
	p := &agentv1.ComposeProject{ProjectName: "shop", ComposeFile: "services:\n  web:\n    image: nginx\n"}
	_, err := svc.Up(context.Background(), p, UpOptions{}, &bytes.Buffer{}, &bytes.Buffer{})
	if err == nil || !strings.Contains(err.Error(), "traefik.http.routers.evil.rule") {
		t.Fatalf("err = %v", err)
	}
	if len(subcmdCalls(r.calls, "up")) != 0 {
		t.Error("the refused project was started")
	}
	removed := false
	for _, c := range r.calls {
		removed = removed || strings.Join(c.Args, " ") == "container rm --force abc123"
	}
	if !removed {
		t.Error("the refused container was left behind")
	}
}

func TestRepositoryComposeCannotPublishPrivilegedOrControlPorts(t *testing.T) {
	cfg, err := parseResolved([]byte(`{"services":{
		"a":{"image":"x","ports":[{"target":22,"published":"22"}]},
		"b":{"image":"x","ports":[{"target":80,"published":"8000-9500"}]},
		"c":{"image":"x","ports":[{"target":80,"published":"70-90"}]},
		"d":{"image":"x","ports":[{"target":80,"published":"8080"}]}}}`))
	if err != nil {
		t.Fatal(err)
	}
	got := strings.Join(CheckResolved(cfg, ResolvedPolicy{Root: "/p", FromRepository: true}), "\n")
	for _, want := range []string{`service "a"`, `service "b"`, `service "c": host ports 80 and 443`} {
		if !strings.Contains(got, want) {
			t.Errorf("missing %q in %s", want, got)
		}
	}
	if strings.Contains(got, `service "d"`) {
		t.Errorf("an ordinary port was refused: %s", got)
	}
	// An inline file passed the API's role check; only the proxy's ports stay refused.
	if got := CheckResolved(cfg, ResolvedPolicy{Root: "/p"}); len(got) != 1 {
		t.Errorf("inline findings = %v", got)
	}
}

// listingRunner answers `volume ls` and `network ls` with names other projects own.
type listingRunner struct{ recorder }

func (r *listingRunner) Run(ctx context.Context, c build.Cmd) error {
	if len(c.Args) > 1 && c.Args[1] == "ls" && (c.Args[0] == "volume" || c.Args[0] == "network") {
		if c.Args[0] == "volume" {
			c.Stdout.Write([]byte("other-1a2b3c4d_data|other-1a2b3c4d\nshared|shop\n"))
		} else {
			c.Stdout.Write([]byte("othernet|\n"))
		}
		return nil
	}
	return r.recorder.Run(ctx, c)
}

func TestUpRefusesVolumesAndNetworksOfOthers(t *testing.T) {
	r := &listingRunner{recorder{config: `{"services":{"web":{"image":"nginx"}},
		"volumes":{"stolen":{"name":"other-1a2b3c4d_data"},"mine":{"name":"shared"},"new":{"name":"shop_new"}},
		"networks":{"n":{"name":"othernet"}}}`}}
	svc := &Service{Runner: r, Dir: t.TempDir(), Binds: denyBinds{}}
	_, err := svc.Up(context.Background(), &agentv1.ComposeProject{ProjectName: "shop", ComposeFile: "services:\n  web:\n    image: nginx\n"},
		UpOptions{}, &bytes.Buffer{}, &bytes.Buffer{})
	if err == nil || !strings.Contains(err.Error(), `volume "stolen"`) || !strings.Contains(err.Error(), `network "n"`) || strings.Contains(err.Error(), "shared") {
		t.Fatalf("err = %v", err)
	}
	if len(subcmdCalls(r.calls, "up"))+len(subcmdCalls(r.calls, "create")) != 0 {
		t.Error("the refused project was created")
	}
}
