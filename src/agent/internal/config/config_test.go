package config

import (
	"crypto/ed25519"
	"crypto/rand"
	"encoding/base64"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
)

func TestMissingFileGivesSafeDefaults(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("Linux host paths: the agent only runs on Linux")
	}
	c, err := Load(filepath.Join(t.TempDir(), "absent.yaml"))
	if err != nil {
		t.Fatal(err)
	}
	if c.StateDir != "/var/lib/aethera" || c.MaxConcurrentCommands != 8 {
		t.Fatalf("defaults = %+v", c)
	}
	if len(c.Policy.AllowedBindPrefixes) != 1 || c.Policy.AllowedBindPrefixes[0] != "/var/lib/aethera" {
		t.Fatalf("default bind allowlist = %v", c.Policy.AllowedBindPrefixes)
	}
	if strings.Join(c.Policy.AllowedLogDrivers, ",") != "json-file,local,none" {
		t.Fatalf("log drivers = %v", c.Policy.AllowedLogDrivers)
	}
	if c.Policy.EffectiveDiskGuardrailPercent() != 92 || c.Policy.EffectiveDiskGuardrailCooldown() != 30*60*1e9 {
		t.Fatalf("disk guardrail defaults = %v / %v", c.Policy.EffectiveDiskGuardrailPercent(), c.Policy.EffectiveDiskGuardrailCooldown())
	}
}

func TestDiskGuardrailConfig(t *testing.T) {
	baseDir := "'" + strings.ReplaceAll(t.TempDir(), "'", "''") + "'"
	prefix := "state_dir: " + baseDir + "\npolicy:\n  allowed_bind_prefixes: [" + baseDir + "]\n"

	// Explicit 0 disables the guardrail instead of falling back to 92.
	c := Default()
	if err := Parse([]byte(prefix+"  disk_guardrail_percent: 0\n  disk_guardrail_cooldown_minutes: 15\n"), c); err != nil {
		t.Fatalf("explicit 0 rejected: %v", err)
	}
	if c.Policy.EffectiveDiskGuardrailPercent() != 0 || c.Policy.DiskGuardrailCooldownMinutes != 15 {
		t.Fatalf("parsed = %v / %d", c.Policy.EffectiveDiskGuardrailPercent(), c.Policy.DiskGuardrailCooldownMinutes)
	}
	// Empty config struct also defaults omitted fields.
	var empty Config
	if err := Parse([]byte(prefix), &empty); err != nil {
		t.Fatalf("empty guardrail config rejected: %v", err)
	}
	if empty.Policy.EffectiveDiskGuardrailPercent() != 92 || empty.Policy.DiskGuardrailCooldownMinutes != 30 {
		t.Fatalf("empty defaults = %v / %d", empty.Policy.EffectiveDiskGuardrailPercent(), empty.Policy.DiskGuardrailCooldownMinutes)
	}
	for _, valid := range []string{"50", "75.5", "99"} {
		if err := Parse([]byte(prefix+"  disk_guardrail_percent: "+valid+"\n"), Default()); err != nil {
			t.Errorf("valid threshold %s rejected: %v", valid, err)
		}
	}
	for name, line := range map[string]string{
		"below 50":          "  disk_guardrail_percent: 49\n",
		"above 99":          "  disk_guardrail_percent: 99.1\n",
		"negative percent":  "  disk_guardrail_percent: -1\n",
		"hundred":           "  disk_guardrail_percent: 100\n",
		"nan":               "  disk_guardrail_percent: .nan\n",
		"negative cooldown": "  disk_guardrail_cooldown_minutes: -5\n",
	} {
		if err := Parse([]byte(prefix+line), Default()); err == nil {
			t.Errorf("%s: accepted", name)
		}
	}
}

func TestParseFullFile(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("Linux host paths: the agent only runs on Linux")
	}
	pub, _, _ := ed25519.GenerateKey(rand.Reader)
	yaml := `
state_dir: /srv/aethera
docker_host: unix:///run/user/1000/docker.sock
trust_system_roots: true
max_concurrent_commands: 3
log_level: debug
release_public_key: ` + base64.StdEncoding.EncodeToString(pub) + `
policy:
  allowed_bind_prefixes: [/srv/aethera, /mnt/data]
  denied_sources: [/mnt/data/private]
  allowed_log_drivers: [local]
  probe_allowlist: [10.0.0.0/8, build.internal]
  forbidden_options: [run_as_root, privileged_ports]
`
	path := filepath.Join(t.TempDir(), "agent.yaml")
	if err := os.WriteFile(path, []byte(yaml), 0o600); err != nil {
		t.Fatal(err)
	}
	c, err := Load(path)
	if err != nil {
		t.Fatal(err)
	}
	if c.StateDir != "/srv/aethera" || !c.TrustSystemRoots || c.MaxConcurrentCommands != 3 || c.Policy.AllowedBindPrefixes[1] != "/mnt/data" {
		t.Fatalf("parsed = %+v", c)
	}
	if k, err := c.ReleaseKey(); err != nil || len(k) != ed25519.PublicKeySize {
		t.Fatalf("release key: %v %v", k, err)
	}
}

func TestStrictParsingFailsClosed(t *testing.T) {
	bad := map[string]string{
		"unknown key":       "state_dirr: /x\n",
		"unknown option":    "policy:\n  forbidden_options: [made_up]\n",
		"relative prefix":   "policy:\n  allowed_bind_prefixes: [data]\n",
		"bad release key":   "release_public_key: not-base64!!\n",
		"short release key": "release_public_key: " + base64.StdEncoding.EncodeToString([]byte("short")) + "\n",
		"not yaml":          "{{{",
	}
	for name, y := range bad {
		if err := Parse([]byte(y), Default()); err == nil {
			t.Errorf("%s: accepted", name)
		}
	}
}

// The shipped example must always parse under the strict loader.
func TestShippedExampleConfigParses(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("Linux host paths: the agent only runs on Linux")
	}
	path := filepath.Join("..", "..", "..", "..", "deploy", "agent", "agent.yaml")
	if _, err := os.Stat(path); err != nil {
		t.Skip("deploy/agent/agent.yaml not found (agent module built outside the repository)")
	}
	c, err := Load(path)
	if err != nil {
		t.Fatal(err)
	}
	if c.StateDir != "/var/lib/aethera" || c.MaxConcurrentCommands != 8 {
		t.Fatalf("example = %+v", c)
	}
}

func TestFinalizeFollowsStateDirOverride(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("Linux host paths: the agent only runs on Linux")
	}
	c := Default()
	c.StateDir = "/data/aeth"
	c.Policy.AllowedBindPrefixes = nil
	c.Finalize()
	if c.Policy.AllowedBindPrefixes[0] != "/data/aeth" {
		t.Fatalf("allowlist = %v", c.Policy.AllowedBindPrefixes)
	}
}

func TestTerminalsCanBeDisabledOnTheServer(t *testing.T) {
	c := Default()
	if c.DisableTerminal {
		t.Fatal("terminals must be on by default")
	}
	// Host paths of whatever this test runs on, so the file validates there too.
	c.StateDir = t.TempDir()
	c.Policy.AllowedBindPrefixes = []string{c.StateDir}
	if err := Parse([]byte("disable_terminal: true\n"), c); err != nil || !c.DisableTerminal {
		t.Fatalf("disable_terminal = %v, err %v", c.DisableTerminal, err)
	}
}
