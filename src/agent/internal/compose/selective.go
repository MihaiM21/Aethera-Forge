package compose

import (
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"io/fs"
	"os"
	"path/filepath"
	"sort"
	"strings"

	agentv1 "github.com/mihaim21/aethera-forge/agent/gen/aethera/agent/v1"
	"github.com/mihaim21/aethera-forge/agent/internal/state"
)

const (
	hashesFileName      = "state.aethera-hashes.json"
	maxBuildDigestFiles = 5000
	maxBuildDigestBytes = 64 << 20 // 64 MiB
)

type projectHashes struct {
	TopLevelHash string            `json:"top_level_hash"`
	Services     map[string]string `json:"services"`
}

type selectiveMode int

const (
	selectiveFull selectiveMode = iota
	selectivePartial
	selectiveSkipAll
)

type selectivePlan struct {
	mode   selectiveMode
	update []string
	kept   []string
	psRes  *agentv1.ComposeResult
}

func hashesPath(projectDir string) string {
	return filepath.Join(projectDir, hashesFileName)
}

func loadProjectHashes(projectDir string) (*projectHashes, error) {
	data, err := os.ReadFile(hashesPath(projectDir))
	if err != nil {
		return nil, err
	}
	var h projectHashes
	if err := json.Unmarshal(data, &h); err != nil {
		return nil, err
	}
	if h.TopLevelHash == "" || h.Services == nil {
		return nil, errors.New("incomplete hash file")
	}
	return &h, nil
}

func saveProjectHashes(projectDir string, h *projectHashes) error {
	data, err := json.MarshalIndent(h, "", "  ")
	if err != nil {
		return err
	}
	return state.WriteFileAtomic(hashesPath(projectDir), data, 0o600)
}

func removeProjectHashes(projectDir string) error {
	err := os.Remove(hashesPath(projectDir))
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	return err
}

func canonicalSHA256(v any) string {
	b, err := json.Marshal(v)
	if err != nil {
		return ""
	}
	sum := sha256.Sum256(b)
	return hex.EncodeToString(sum[:])
}

func topLevelHash(cfg *resolvedConfig) string {
	top := map[string]any{}
	if len(cfg.raw) > 0 {
		for k, v := range cfg.raw {
			if k == "services" || k == "name" {
				continue
			}
			top[k] = v
		}
	} else {
		if cfg.Networks != nil {
			top["networks"] = cfg.Networks
		}
		if cfg.Volumes != nil {
			top["volumes"] = cfg.Volumes
		}
		if cfg.Secrets != nil {
			top["secrets"] = cfg.Secrets
		}
		if cfg.Configs != nil {
			top["configs"] = cfg.Configs
		}
	}
	return canonicalSHA256(top)
}

func computeProjectHashes(cfg *resolvedConfig, pr *project) (*projectHashes, map[string]bool) {
	h := &projectHashes{
		TopLevelHash: topLevelHash(cfg),
		Services:     make(map[string]string, len(cfg.Services)),
	}
	unstable := map[string]bool{}
	for _, name := range sortedKeys(cfg.Services) {
		digest, ok := computeServiceHash(cfg.Services[name], pr)
		if !ok {
			unstable[name] = true
			continue
		}
		h.Services[name] = digest
	}
	return h, unstable
}

func computeServiceHash(svc map[string]any, pr *project) (string, bool) {
	defHash := canonicalSHA256(svc)
	buildCfg := svc["build"]
	if buildCfg == nil {
		return defHash, true
	}
	ctxDigest, ok := computeBuildDigest(buildCfg, pr)
	if !ok {
		return "", false
	}
	sum := sha256.Sum256([]byte(defHash + "\x00" + ctxDigest))
	return hex.EncodeToString(sum[:]), true
}

func computeBuildDigest(buildCfg any, pr *project) (string, bool) {
	ctxPath, dockerfile := "", ""
	switch b := buildCfg.(type) {
	case string:
		ctxPath = b
	case map[string]any:
		ctxPath, _ = b["context"].(string)
		dockerfile, _ = b["dockerfile"].(string)
	}
	fallback := func() (string, bool) {
		if pr.commit != "" {
			return "commit:" + pr.commit, true
		}
		return "", false
	}
	if ctxPath == "" || strings.Contains(ctxPath, "://") {
		if pr.commit != "" {
			return "commit:" + pr.commit, true
		}
		return "ctx:" + ctxPath, true
	}
	if !filepath.IsAbs(ctxPath) {
		ctxPath = filepath.Join(pr.root, filepath.FromSlash(ctxPath))
	}
	ctxClean := filepath.Clean(ctxPath)
	skipProjectArtifacts := filepath.Clean(pr.dir) == ctxClean

	h := sha256.New()
	files := 0
	var totalBytes int64

	walkErr := filepath.WalkDir(ctxClean, func(path string, d fs.DirEntry, err error) error {
		if err != nil {
			return err
		}
		rel, rerr := filepath.Rel(ctxClean, path)
		if rerr != nil {
			return rerr
		}
		if rel == "." {
			return nil
		}
		name := d.Name()
		if d.IsDir() {
			if name == ".git" {
				return filepath.SkipDir
			}
			if skipProjectArtifacts && filepath.Dir(rel) == "." && strings.HasPrefix(name, ".run-") {
				return filepath.SkipDir
			}
			return nil
		}
		if skipProjectArtifacts && rel == hashesFileName {
			return nil
		}
		files++
		if files > maxBuildDigestFiles {
			return errDigestCap
		}
		slashRel := filepath.ToSlash(rel)
		if d.Type()&os.ModeSymlink != 0 {
			target, lerr := os.Readlink(path)
			if lerr != nil {
				return lerr
			}
			fmt.Fprintf(h, "L\x00%s\x00%s\x00", slashRel, target)
			return nil
		}
		if !d.Type().IsRegular() {
			return nil
		}
		n, err := hashFileBounded(h, "F", slashRel, path, maxBuildDigestBytes-totalBytes)
		if err != nil {
			return err
		}
		totalBytes += n
		return nil
	})
	if walkErr != nil {
		return fallback()
	}

	if dockerfile != "" && !strings.Contains(dockerfile, "://") {
		dfPath := dockerfile
		if !filepath.IsAbs(dfPath) {
			dfPath = filepath.Join(ctxClean, filepath.FromSlash(dockerfile))
		}
		if !within(realPath(ctxClean), realPath(dfPath)) {
			n, err := hashFileBounded(h, "D", filepath.ToSlash(dockerfile), dfPath, maxBuildDigestBytes-totalBytes)
			if err != nil {
				return fallback()
			}
			totalBytes += n
		}
	}
	return "tree:" + hex.EncodeToString(h.Sum(nil)), true
}

var errDigestCap = errors.New("build context digest limit reached")

func hashFileBounded(w io.Writer, kind, rel, path string, remaining int64) (int64, error) {
	info, err := os.Stat(path)
	if err != nil {
		return 0, err
	}
	if info.Size() > remaining {
		return 0, errDigestCap
	}
	f, err := os.Open(path)
	if err != nil {
		return 0, err
	}
	defer f.Close()
	fmt.Fprintf(w, "%s\x00%s\x00%d\x00", kind, rel, info.Size())
	n, err := io.Copy(w, io.LimitReader(f, remaining+1))
	if err != nil {
		return n, err
	}
	if n > remaining {
		return n, errDigestCap
	}
	return n, nil
}

func dependsOnServices(v any) []string {
	switch t := v.(type) {
	case map[string]any:
		return sortedKeys(t)
	case []any:
		out := make([]string, 0, len(t))
		for _, e := range t {
			if s, ok := e.(string); ok && s != "" {
				out = append(out, s)
			}
		}
		sort.Strings(out)
		return out
	}
	return nil
}

func hasInternalDependsOn(cfg *resolvedConfig, targets []string) bool {
	targetSet := make(map[string]bool, len(targets))
	for _, name := range targets {
		targetSet[name] = true
	}
	for _, name := range targets {
		svc := cfg.Services[name]
		for _, dep := range dependsOnServices(svc["depends_on"]) {
			if targetSet[dep] {
				return true
			}
		}
	}
	return false
}

func propagateDependsOn(cfg *resolvedConfig, changed map[string]bool) {
	dependents := map[string][]string{}
	for svcName, svc := range cfg.Services {
		for _, dep := range dependsOnServices(svc["depends_on"]) {
			dependents[dep] = append(dependents[dep], svcName)
		}
	}
	queue := make([]string, 0, len(changed))
	for name := range changed {
		queue = append(queue, name)
	}
	for len(queue) > 0 {
		cur := queue[0]
		queue = queue[1:]
		for _, d := range dependents[cur] {
			if !changed[d] {
				changed[d] = true
				queue = append(queue, d)
			}
		}
	}
}

func hasNoRestartPolicy(svc map[string]any) bool {
	r, _ := svc["restart"].(string)
	return r == "" || r == "no"
}

func serviceStatusOK(svc map[string]any, containers []*agentv1.ComposeServiceStatus) bool {
	if len(containers) == 0 {
		return false
	}
	noRestart := hasNoRestartPolicy(svc)
	for _, c := range containers {
		switch c.GetState() {
		case agentv1.ContainerState_CONTAINER_STATE_RUNNING:
			if c.GetHealth() == agentv1.ContainerHealth_CONTAINER_HEALTH_UNHEALTHY || c.GetHealth() == agentv1.ContainerHealth_CONTAINER_HEALTH_STARTING {
				return false
			}
		case agentv1.ContainerState_CONTAINER_STATE_EXITED:
			if c.GetExitCode() != 0 || !noRestart {
				return false
			}
		default:
			return false
		}
	}
	return true
}

func (s *Service) planSelective(pr *project, cfg *resolvedConfig, cur *projectHashes, unstable map[string]bool, psRes *agentv1.ComposeResult) selectivePlan {
	if len(cfg.Services) == 0 {
		return selectivePlan{mode: selectiveFull}
	}
	prev, err := loadProjectHashes(pr.dir)
	if err != nil || prev.TopLevelHash != cur.TopLevelHash {
		return selectivePlan{mode: selectiveFull}
	}
	// If any previously deployed service was removed from the compose file,
	// run a full deploy so removal/orphan handling behaves normally.
	for name := range prev.Services {
		if _, ok := cfg.Services[name]; !ok {
			return selectivePlan{mode: selectiveFull}
		}
	}

	changed := map[string]bool{}
	for _, name := range sortedKeys(cfg.Services) {
		if unstable[name] {
			changed[name] = true
			continue
		}
		prevHash, ok := prev.Services[name]
		if !ok || prevHash != cur.Services[name] {
			changed[name] = true
		}
	}
	propagateDependsOn(cfg, changed)

	byService := map[string][]*agentv1.ComposeServiceStatus{}
	for _, st := range psRes.GetServices() {
		byService[st.GetService()] = append(byService[st.GetService()], st)
	}
	addedUnhealthy := false
	for _, name := range sortedKeys(cfg.Services) {
		if changed[name] {
			continue
		}
		if !serviceStatusOK(cfg.Services[name], byService[name]) {
			changed[name] = true
			addedUnhealthy = true
		}
	}
	if addedUnhealthy {
		propagateDependsOn(cfg, changed)
	}

	if len(changed) == len(cfg.Services) {
		return selectivePlan{mode: selectiveFull}
	}
	if len(changed) == 0 {
		return selectivePlan{mode: selectiveSkipAll, psRes: psRes}
	}
	var update, kept []string
	for _, name := range sortedKeys(cfg.Services) {
		if changed[name] {
			update = append(update, name)
		} else {
			kept = append(kept, name)
		}
	}
	return selectivePlan{mode: selectivePartial, update: update, kept: kept}
}
