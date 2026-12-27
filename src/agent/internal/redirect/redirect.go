// Package redirect sends new connections for a few ports of this host to one container for a short time, whoever holds the ports. It is what lets
// two proxies exchange ports 80 and 443 without refusing anybody (ADR 0021).
//
// It uses two nftables tables of its own and never touches Docker's rules. The ports are in sets whose elements expire: if the agent dies half
// way, the kernel forgets the redirection by itself.
package redirect

import (
	"errors"
	"net/netip"
	"time"
)

// ErrUnsupported: this system has no nftables, or the agent may not change them.
var ErrUnsupported = errors.New("this server cannot redirect connections (nftables and CAP_NET_ADMIN are needed)")

// Host is the redirector of this host.
type Host struct{}

// On redirects new IPv4 connections for ports to the same ports of target, for at most ttl. Connections that end in a program on this host
// (loopback, and IPv6, for which Docker uses its userland proxy) cannot be redirected to a container: their first packet is dropped, and the
// client sends it again a moment later instead of being refused. Established connections are left alone.
func (Host) On(target netip.Addr, ports []uint16, ttl time.Duration) error { return on(target, ports, ttl) }

// Off removes the redirection. Without one it does nothing.
func (Host) Off() error { return off() }
