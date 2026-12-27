//go:build linux

package redirect

import (
	"net"
	"net/netip"
	"testing"
	"time"
)

// Needs CAP_NET_ADMIN: skipped for an ordinary user. In a container of its own:
//
//	go test -c -o redirect.test ./internal/redirect && docker run --rm --privileged -v $PWD/redirect.test:/t alpine /t -test.v
func TestConnectionsToThisHostWaitAndTheKernelForgets(t *testing.T) {
	l, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	defer l.Close()
	go func() {
		for {
			c, err := l.Accept()
			if err != nil {
				return
			}
			c.Close()
		}
	}()
	port := uint16(l.Addr().(*net.TCPAddr).Port)
	dial := func() (time.Duration, error) {
		start := time.Now()
		c, err := net.DialTimeout("tcp", l.Addr().String(), 10*time.Second)
		if err == nil {
			c.Close()
		}
		return time.Since(start), err
	}
	target := netip.MustParseAddr("10.1.2.3")
	if err := (Host{}).On(target, []uint16{port}, time.Minute); err != nil {
		t.Skipf("no redirection here: %v", err)
	}
	defer func() { _ = Host{}.Off() }()
	time.AfterFunc(500*time.Millisecond, func() { _ = Host{}.Off() })
	if took, err := dial(); err != nil || took < 500*time.Millisecond {
		t.Fatalf("connected after %s, %v: want it to wait for the end of the redirection", took, err)
	}
	// Twice in a row, and then nobody ends it: an agent that died.
	for range 2 {
		if err := (Host{}).On(target, []uint16{port}, 700*time.Millisecond); err != nil {
			t.Fatal(err)
		}
	}
	if took, err := dial(); err != nil || took < 700*time.Millisecond || took > 5*time.Second {
		t.Fatalf("connected after %s, %v: want the kernel to forget the redirection", took, err)
	}
	if err := (Host{}).On(netip.MustParseAddr("::1"), []uint16{port}, time.Second); err == nil {
		t.Fatal("an IPv6 target cannot work")
	}
}
