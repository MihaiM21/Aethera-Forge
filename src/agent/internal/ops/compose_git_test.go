package ops

import (
	"context"
	"errors"
	"strings"
	"testing"

	agentv1 "github.com/mihaim21/aethera-forge/agent/gen/aethera/agent/v1"
	"github.com/mihaim21/aethera-forge/agent/internal/build"
	"github.com/mihaim21/aethera-forge/agent/internal/compose"
	"github.com/mihaim21/aethera-forge/agent/internal/dispatch"
)

func TestComposeGitCapabilityNeedsGit(t *testing.T) {
	d, _ := newDeps()
	d.Compose = &compose.Service{}
	d.LookPath = func(string) (string, error) { return "", errors.New("not installed") }
	if got := strings.Join(d.Capabilities(), " "); strings.Contains(got, CapComposeGit) || !strings.Contains(got, CapCompose) {
		t.Errorf("without git: %s", got)
	}
	d.LookPath = func(f string) (string, error) { return "/usr/bin/" + f, nil }
	if got := strings.Join(d.Capabilities(), " "); !strings.Contains(got, "compose.git") {
		t.Errorf("with git: %s", got)
	}
	// Without a compose subsystem there is no compose.git either.
	d.Compose = nil
	if got := strings.Join(d.Capabilities(), " "); strings.Contains(got, "compose.git") {
		t.Errorf("without compose: %s", got)
	}
}

func TestComposeGitProjectOnAnAgentWithoutGitIsUnsupported(t *testing.T) {
	d, _ := newDeps()
	d.LookPath = func(string) (string, error) { return "", errors.New("not installed") }
	err := d.needGit(&agentv1.ComposeProject{Git: &agentv1.GitSource{Url: "https://example.com/a.git"}})
	var de *dispatch.Error
	if !errors.As(err, &de) || de.Code != agentv1.ErrorCode_ERROR_CODE_UNSUPPORTED {
		t.Fatalf("err = %v", err)
	}
	if err := d.needGit(&agentv1.ComposeProject{ComposeFile: "services: {}"}); err != nil {
		t.Errorf("inline project refused: %v", err)
	}
}

func TestComposeErrorCodes(t *testing.T) {
	code := func(err error) agentv1.ErrorCode {
		var de *dispatch.Error
		if !errors.As(composeError(err), &de) {
			t.Fatalf("not a dispatch error: %v", err)
		}
		return de.Code
	}
	if c := code(&compose.ValidationError{Err: errors.New("x"), Invalid: true}); c != agentv1.ErrorCode_ERROR_CODE_INVALID_ARGUMENT {
		t.Errorf("invalid = %v", c)
	}
	if c := code(&compose.ValidationError{Err: errors.New("x")}); c != agentv1.ErrorCode_ERROR_CODE_POLICY_VIOLATION {
		t.Errorf("policy = %v", c)
	}
	if c := code(&build.Failure{Code: agentv1.ErrorCode_ERROR_CODE_GIT_FAILED, Err: errors.New("x")}); c != agentv1.ErrorCode_ERROR_CODE_GIT_FAILED {
		t.Errorf("git = %v", c)
	}
	if c := code(errors.New("compose up: exit 1")); c != agentv1.ErrorCode_ERROR_CODE_BUILD_FAILED {
		t.Errorf("runtime = %v", c)
	}
}

type composeRecorder struct {
	calls [][]string
}

func (r *composeRecorder) Run(_ context.Context, c build.Cmd) error {
	r.calls = append(r.calls, append([]string{c.Name}, c.Args...))
	for _, a := range c.Args {
		if a == "config" && c.Stdout != nil {
			_, _ = c.Stdout.Write([]byte(`{"services":{"web":{"image":"nginx"},"db":{"image":"postgres"}}}`))
			return nil
		}
		if a == "ps" && c.Stdout != nil {
			_, _ = c.Stdout.Write([]byte(`{"ID":"1","Service":"web","State":"running"}` + "\n" + `{"ID":"2","Service":"db","State":"running"}` + "\n"))
			return nil
		}
	}
	return nil
}

func TestComposeUpPassesSelectiveFlag(t *testing.T) {
	r := &composeRecorder{}
	d, _ := newDeps()
	d.Compose = &compose.Service{Runner: r, Dir: t.TempDir()}
	proj := &agentv1.ComposeProject{
		ProjectName: "app",
		ComposeFile: "services:\n  web:\n    image: nginx\n  db:\n    image: postgres\n",
	}
	env := &dispatch.Env{
		Cmd: &agentv1.Command{
			CommandId: "c1",
			Request: &agentv1.Command_ComposeUp{ComposeUp: &agentv1.ComposeUp{
				Project: proj, Selective: true,
			}},
		},
		Progress: func(string, string, int32) {},
	}
	if _, err := d.composeUp(context.Background(), env); err != nil {
		t.Fatalf("first composeUp: %v", err)
	}
	r.calls = nil
	if _, err := d.composeUp(context.Background(), env); err != nil {
		t.Fatalf("second composeUp: %v", err)
	}
	for _, call := range r.calls {
		for _, arg := range call {
			if arg == "up" {
				t.Fatalf("expected Selective=true to skip unchanged up, got call %v", call)
			}
		}
	}
}
