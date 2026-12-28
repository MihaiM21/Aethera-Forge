// Package bridge is the small TCP forwarder behind `aethera-agent bridge` (ADR 0019). It runs in a container of its own, next to the
// proxy of the platform an application moves away from: that proxy sees one more copy of the application, and the bridge passes the
// connections on to the copy that runs in Aethera. It never looks at the traffic, so headers, TLS details and websockets are untouched.
package bridge

import (
	"context"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"os"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

// Config says what is forwarded where.
type Config struct {
	// Ports the bridge listens on; each is forwarded to the same port of Target. None: the bridge only answers on HealthPort.
	Ports []int
	// Target is a host name, resolved for every connection: a new deployment of the application is picked up by itself.
	Target string
	// HealthPort answers 200 to every request. The other platform's copies have nothing there, which is how its proxy tells them apart.
	HealthPort int
	// Hold is how long a connection waits for a target that does not answer yet, until the first one reached it. An application whose data is
	// being copied has no container to answer: its visitors wait instead of getting an error.
	Hold time.Duration
	// Grace is the same for a target that was there before: a deployment that replaces its container takes it away for a moment. Shorter, because
	// it may also be down for good.
	Grace time.Duration
	// Drain is how long open connections may finish after a stop.
	Drain time.Duration
	// Listen opens a listener (tests).
	Listen func(port int) (net.Listener, error)
}

const (
	dialTimeout = 5 * time.Second
	// holdRetry is how often a held connection tries the target again.
	holdRetry = 250 * time.Millisecond
	// holdBuffer is how much of a request is read while it is held.
	holdBuffer = 8 << 10
)

// ServedPath of the health port answers 200 once a connection reached the target, 503 before.
const ServedPath = "/served"

// ParsePorts reads "3000,8080"; empty means none.
func ParsePorts(s string) ([]int, error) {
	var ports []int
	for _, f := range strings.FieldsFunc(s, func(r rune) bool { return r == ',' || r == ' ' }) {
		p, err := strconv.Atoi(f)
		if err != nil || p < 1 || p > 65535 {
			return nil, fmt.Errorf("invalid port %q", f)
		}
		ports = append(ports, p)
	}
	return ports, nil
}

// Run forwards until ctx ends. Then it stops accepting at once, so a proxy that still knows the bridge is refused immediately and tries
// the next copy, and gives the open connections Drain to finish.
func Run(ctx context.Context, cfg Config) error {
	if len(cfg.Ports) > 0 && cfg.Target == "" {
		return errors.New("a target is required")
	}
	if len(cfg.Ports) == 0 && cfg.HealthPort == 0 {
		return errors.New("nothing to do: neither a port nor a health port")
	}
	listen := cfg.Listen
	if listen == nil {
		listen = func(port int) (net.Listener, error) { return net.Listen("tcp", fmt.Sprintf(":%d", port)) }
	}

	var served atomic.Int64
	var listeners []net.Listener
	closeAll := func() {
		for _, l := range listeners {
			_ = l.Close()
		}
	}
	defer closeAll()

	if cfg.HealthPort != 0 {
		l, err := listen(cfg.HealthPort)
		if err != nil {
			return err
		}
		listeners = append(listeners, l)
		srv := &http.Server{ReadHeaderTimeout: 5 * time.Second, Handler: http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
			// Whether the other platform's proxy sends anything here yet; every other path says that the bridge is alive.
			if r.URL.Path == ServedPath && served.Load() == 0 {
				w.WriteHeader(http.StatusServiceUnavailable)
			}
		})}
		go func() { _ = srv.Serve(l) }()
		defer srv.Close()
	}

	// Connections outlive the stop signal by Drain, no longer.
	conns, cancel := context.WithCancel(context.WithoutCancel(ctx))
	defer cancel()
	var open sync.WaitGroup
	for _, port := range cfg.Ports {
		l, err := listen(port)
		if err != nil {
			return err
		}
		listeners = append(listeners, l)
		target := net.JoinHostPort(cfg.Target, strconv.Itoa(port))
		go func() {
			for {
				c, err := l.Accept()
				if errors.Is(err, net.ErrClosed) {
					return
				}
				if err != nil {
					time.Sleep(50 * time.Millisecond) // out of descriptors, for example: it passes
					continue
				}
				open.Add(1)
				go func() {
					defer open.Done()
					forward(conns, c, target, cfg.Hold, cfg.Grace, &served)
				}()
			}
		}()
	}

	<-ctx.Done()
	closeAll()
	done := make(chan struct{})
	go func() { open.Wait(); close(done) }()
	select {
	case <-done:
	case <-time.After(cfg.Drain):
	}
	return nil
}

func forward(ctx context.Context, client net.Conn, target string, hold, grace time.Duration, served *atomic.Int64) {
	defer client.Close()
	// Every address of the name is tried in turn: during a deployment it stands for the old and the new container.
	d := net.Dialer{Timeout: dialTimeout}
	server, err := d.DialContext(ctx, "tcp", target)
	var early []byte
	for start := time.Now(); err != nil; server, err = d.DialContext(ctx, "tcp", target) {
		patience := hold
		if served.Load() > 0 {
			patience = grace
		}
		if ctx.Err() != nil || time.Since(start) >= patience {
			return
		}
		var gone bool
		if early, gone = wait(client, early); gone {
			return // whoever asked gave up: the application must not see a request that nobody waits for
		}
	}
	defer server.Close()
	served.Add(1)
	if len(early) > 0 {
		if _, err := server.Write(early); err != nil {
			return
		}
	}
	stop := context.AfterFunc(ctx, func() { client.Close(); server.Close() })
	defer stop()

	done := make(chan struct{}, 2)
	pipe := func(dst, src net.Conn) {
		_, _ = io.Copy(dst, src)
		// One side is finished; the other may still be answering.
		if c, ok := dst.(interface{ CloseWrite() error }); ok {
			_ = c.CloseWrite()
		}
		done <- struct{}{}
	}
	go pipe(server, client)
	go pipe(client, server)
	<-done
	<-done
}

// wait passes holdRetry and reads what the client sends meanwhile, which is also how a client that left is noticed.
func wait(client net.Conn, early []byte) (read []byte, gone bool) {
	if len(early) >= holdBuffer {
		time.Sleep(holdRetry)
		return early, false
	}
	until := time.Now().Add(holdRetry)
	_ = client.SetReadDeadline(until)
	buf := make([]byte, holdBuffer-len(early))
	n, err := client.Read(buf)
	_ = client.SetReadDeadline(time.Time{})
	early = append(early, buf[:n]...)
	if err != nil && !errors.Is(err, os.ErrDeadlineExceeded) {
		return early, true
	}
	time.Sleep(time.Until(until))
	return early, false
}
