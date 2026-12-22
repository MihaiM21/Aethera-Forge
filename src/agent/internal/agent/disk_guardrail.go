package agent

import (
	"context"
	"fmt"
	"path/filepath"
	"time"

	"github.com/shirou/gopsutil/v4/disk"
	"google.golang.org/protobuf/types/known/timestamppb"

	agentv1 "github.com/mihaim21/aethera-forge/agent/gen/aethera/agent/v1"
	"github.com/mihaim21/aethera-forge/agent/internal/events"
)

const defaultDiskGuardrailInterval = time.Minute

// DiskSample describes disk usage for a monitored path.
type DiskSample struct {
	Path       string
	MountPoint string
	TotalBytes uint64
	UsedBytes  uint64
	Percent    float64
}

func (a *Agent) diskGuardrailPaths() []string {
	candidates := []string{"/", "/var/lib/docker"}
	if a.o.Config != nil && a.o.Config.StateDir != "" {
		candidates = append(candidates, a.o.Config.StateDir)
	}
	seen := make(map[string]bool, len(candidates))
	out := make([]string, 0, len(candidates))
	for _, p := range candidates {
		c := filepath.Clean(p)
		if c == "" || seen[c] {
			continue
		}
		seen[c] = true
		out = append(out, c)
	}
	return out
}

func measureDiskUsage(ctx context.Context, paths []string) []DiskSample {
	seenDev := map[uint64]bool{}
	seenPath := map[string]bool{}
	var out []DiskSample
	for _, p := range paths {
		clean := filepath.Clean(p)
		if seenPath[clean] {
			continue
		}
		if dev, ok := statDevID(clean); ok {
			if seenDev[dev] {
				continue
			}
			seenDev[dev] = true
		}
		u, err := disk.UsageWithContext(ctx, clean)
		if err != nil || u == nil || u.Total == 0 {
			continue
		}
		seenPath[clean] = true
		out = append(out, DiskSample{
			Path:       clean,
			MountPoint: u.Path,
			TotalBytes: u.Total,
			UsedBytes:  u.Used,
			Percent:    float64(u.Used) / float64(u.Total) * 100,
		})
	}
	return out
}

// diskGuardrailLoop runs independently of the gRPC session so disk exhaustion
// can be mitigated safely while the control plane is unreachable (ADR 0014).
func (a *Agent) diskGuardrailLoop(ctx context.Context) {
	interval := a.o.DiskGuardrailInterval
	if interval <= 0 {
		interval = defaultDiskGuardrailInterval
	}
	t := time.NewTicker(interval)
	defer t.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-t.C:
			a.checkDiskGuardrail(ctx)
		}
	}
}

func (a *Agent) checkDiskGuardrail(ctx context.Context) {
	threshold := a.o.Config.Policy.EffectiveDiskGuardrailPercent()
	if threshold <= 0 {
		return
	}
	measure := a.o.DiskUsageFn
	if measure == nil {
		measure = measureDiskUsage
	}
	samples := measure(ctx, a.diskGuardrailPaths())
	var worst *DiskSample
	for i := range samples {
		s := &samples[i]
		if s.Percent >= threshold && (worst == nil || s.Percent > worst.Percent) {
			worst = s
		}
	}

	now := a.o.Now()
	cooldown := a.o.Config.Policy.EffectiveDiskGuardrailCooldown()

	a.guardrailMu.Lock()
	if worst == nil {
		wasHigh := a.guardrailHigh
		a.guardrailHigh = false
		a.guardrailMu.Unlock()
		if wasHigh {
			a.log.Info("disk usage back below guardrail threshold", "threshold_percent", threshold)
		}
		return
	}
	a.guardrailHigh = true
	if !a.lastGuardrail.IsZero() && now.Sub(a.lastGuardrail) < cooldown {
		a.guardrailMu.Unlock()
		return
	}
	a.lastGuardrail = now
	a.guardrailMu.Unlock()

	reclaimed, removedImages, err := a.pruneSafeDockerData(ctx)
	if err != nil {
		a.log.Warn("autonomous disk guardrail prune finished with error",
			"path", worst.Path, "percent", worst.Percent, "threshold_percent", threshold,
			"reclaimed_bytes", reclaimed, "removed_images", removedImages, "error", err.Error())
	} else {
		a.log.Info("autonomous disk guardrail prune completed",
			"path", worst.Path, "percent", worst.Percent, "threshold_percent", threshold,
			"reclaimed_bytes", reclaimed, "removed_images", removedImages)
	}

	msg := fmt.Sprintf("disk usage %.1f%% on %s reached guardrail threshold %.1f%%; reclaimed %d bytes (%d dangling images removed)",
		worst.Percent, worst.Path, threshold, reclaimed, removedImages)
	if err != nil {
		msg += "; prune error: " + err.Error()
	}
	a.publishEvent(&agentv1.EventNotice{
		EventId:    events.NewID(),
		Type:       agentv1.EventType_EVENT_TYPE_DISK_PRESSURE,
		OccurredAt: timestamppb.New(now),
		Message:    msg,
	})
}

func isDanglingImage(im *agentv1.ImageInfo) bool {
	if len(im.GetRepoDigests()) > 0 {
		return false
	}
	if len(im.GetRepoTags()) == 0 {
		return true
	}
	for _, t := range im.GetRepoTags() {
		if t != "<none>:<none>" {
			return false
		}
	}
	return true
}

// pruneSafeDockerData removes only unused dangling images and BuildKit build
// cache. It never removes volumes, stopped containers, or tagged images.
func (a *Agent) pruneSafeDockerData(ctx context.Context) (reclaimed int64, removedImages int, err error) {
	if a.o.Docker == nil {
		return 0, 0, nil
	}
	images, err := a.o.Docker.ImageList(ctx, false, nil, "")
	if err != nil {
		return 0, 0, fmt.Errorf("list images: %w", err)
	}
	cons, err := a.o.Docker.ContainerList(ctx, true, nil, "")
	if err != nil {
		return 0, 0, fmt.Errorf("list containers: %w", err)
	}
	usedID := make(map[string]bool, len(cons))
	for _, c := range cons {
		usedID[c.GetImageId()] = true
	}
	for _, im := range images {
		if usedID[im.GetId()] || im.GetContainersUsing() > 0 || !isDanglingImage(im) {
			continue
		}
		if _, rerr := a.o.Docker.ImageRemove(ctx, im.GetId(), false); rerr != nil {
			if ctx.Err() != nil {
				return reclaimed, removedImages, ctx.Err()
			}
			continue
		}
		removedImages++
		reclaimed += im.GetSizeBytes()
	}
	cacheReclaimed, cacheErr := a.o.Docker.BuildCachePrune(ctx)
	if cacheErr == nil {
		reclaimed += cacheReclaimed
	}
	return reclaimed, removedImages, cacheErr
}
