package policy

import (
	"slices"
	"testing"
)

func TestForeignRoutingLabels(t *testing.T) {
	got := ForeignRoutingLabels(
		map[string]string{"traefik.enable": "true", "Traefik.http.routers.x.rule": "r", "traefik.docker.network": "n", "maintainer": "me"},
		map[string]string{"traefik.enable": "true"})
	if want := []string{"Traefik.http.routers.x.rule", "traefik.docker.network"}; !slices.Equal(got, want) {
		t.Fatalf("got %v, want %v", got, want)
	}
	if out := ForeignRoutingLabels(map[string]string{"traefik.enable": "False"}, nil); len(out) != 0 {
		t.Fatalf("an opt-out is allowed: %v", out)
	}
}
