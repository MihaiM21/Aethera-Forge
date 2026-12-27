//go:build !linux

package redirect

import (
	"net/netip"
	"time"
)

func on(netip.Addr, []uint16, time.Duration) error { return ErrUnsupported }
func off() error                                   { return nil }
