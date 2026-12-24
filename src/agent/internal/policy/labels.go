package policy

import (
	"sort"
	"strings"
)

// RoutingLabel reports whether a container label steers the reverse proxy. Only the control plane sets those (and an
// administrator through it): a label of an image or of a compose file could otherwise send another application's host to its
// own container (ADR 0006). traefik.enable=false only opts out.
func RoutingLabel(key, value string) bool {
	k := strings.ToLower(key)
	if !strings.HasPrefix(k, "traefik.") {
		return false
	}
	return k != "traefik.enable" || !strings.EqualFold(strings.TrimSpace(value), "false")
}

// ForeignRoutingLabels is the routing labels of found (an image's or a container's) that own does not set, sorted.
func ForeignRoutingLabels(found, own map[string]string) []string {
	var out []string
	for k, v := range found {
		if _, ok := own[k]; !ok && RoutingLabel(k, v) {
			out = append(out, k)
		}
	}
	sort.Strings(out)
	return out
}
