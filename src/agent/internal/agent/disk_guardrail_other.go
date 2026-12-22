//go:build !linux

package agent

func statDevID(string) (uint64, bool) {
	return 0, false
}
