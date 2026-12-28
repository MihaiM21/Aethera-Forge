package bridge

import (
	"bufio"
	"context"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"os"
	"testing"
	"time"
)

// start runs a bridge whose listeners are on free ports; addr maps the configured port to the real one.
func start(t *testing.T, cfg Config) (addr map[int]string, stop func(), done chan error) {
	t.Helper()
	addr = map[int]string{}
	opened := make(chan struct{}, 8)
	cfg.Listen = func(port int) (net.Listener, error) {
		l, err := net.Listen("tcp", "127.0.0.1:0")
		if err == nil {
			addr[port] = l.Addr().String()
			opened <- struct{}{}
		}
		return l, err
	}
	ctx, cancel := context.WithCancel(context.Background())
	done = make(chan error, 1)
	go func() { done <- Run(ctx, cfg) }()
	n := len(cfg.Ports)
	if cfg.HealthPort != 0 {
		n++
	}
	for range n {
		<-opened
	}
	t.Cleanup(cancel)
	return addr, cancel, done
}

// echo answers every line with "<line>!" until the client is done, then says goodbye.
func echo(t *testing.T) int {
	t.Helper()
	l, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { l.Close() })
	go func() {
		for {
			c, err := l.Accept()
			if err != nil {
				return
			}
			go func() {
				defer c.Close()
				s := bufio.NewScanner(c)
				for s.Scan() {
					fmt.Fprintf(c, "%s!\n", s.Text())
				}
				fmt.Fprint(c, "bye\n")
			}()
		}
	}()
	return l.Addr().(*net.TCPAddr).Port
}

func TestForwardsBothWaysAndKeepsAHalfClosedConnection(t *testing.T) {
	port := echo(t)
	addr, _, _ := start(t, Config{Ports: []int{port}, Target: "127.0.0.1", Drain: time.Second})
	c, err := net.Dial("tcp", addr[port])
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	fmt.Fprint(c, "one\ntwo\n")
	_ = c.(*net.TCPConn).CloseWrite()
	got, _ := io.ReadAll(c)
	if string(got) != "one!\ntwo!\nbye\n" {
		t.Fatalf("got %q", got)
	}
}

func TestStopRefusesNewConnectionsAndLetsOpenOnesFinish(t *testing.T) {
	port := echo(t)
	addr, stop, done := start(t, Config{Ports: []int{port}, Target: "127.0.0.1", Drain: 5 * time.Second})
	c, err := net.Dial("tcp", addr[port])
	if err != nil {
		t.Fatal(err)
	}
	r := bufio.NewReader(c)
	fmt.Fprint(c, "before\n")
	if s, _ := r.ReadString('\n'); s != "before!\n" {
		t.Fatalf("got %q", s)
	}

	stop()
	deadline := time.Now().Add(2 * time.Second)
	for {
		n, err := net.Dial("tcp", addr[port])
		if err != nil {
			break
		}
		n.Close()
		if time.Now().After(deadline) {
			t.Fatal("still accepting after the stop")
		}
		time.Sleep(10 * time.Millisecond)
	}
	fmt.Fprint(c, "after\n")
	if s, _ := r.ReadString('\n'); s != "after!\n" {
		t.Fatalf("an open connection was cut: %q", s)
	}
	c.Close()
	select {
	case err := <-done:
		if err != nil {
			t.Fatal(err)
		}
	case <-time.After(3 * time.Second):
		t.Fatal("did not end once the last connection was closed")
	}
}

func TestDrainIsLimited(t *testing.T) {
	port := echo(t)
	addr, stop, done := start(t, Config{Ports: []int{port}, Target: "127.0.0.1", Drain: 100 * time.Millisecond})
	c, err := net.Dial("tcp", addr[port])
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	stop()
	select {
	case <-done:
	case <-time.After(3 * time.Second):
		t.Fatal("an idle connection kept the bridge alive")
	}
}

func TestHealthPortAnswersWhateverTheTargetDoes(t *testing.T) {
	addr, _, _ := start(t, Config{HealthPort: 1})
	res, err := http.Get("http://" + addr[1] + "/any")
	if err != nil {
		t.Fatal(err)
	}
	res.Body.Close()
	if res.StatusCode != http.StatusOK {
		t.Fatalf("status %d", res.StatusCode)
	}
}

func TestServedTellsWhenTrafficArrives(t *testing.T) {
	port := echo(t)
	addr, _, _ := start(t, Config{Ports: []int{port}, Target: "127.0.0.1", HealthPort: 1, Drain: time.Second})
	status := func() int {
		res, err := http.Get("http://" + addr[1] + ServedPath)
		if err != nil {
			t.Fatal(err)
		}
		res.Body.Close()
		return res.StatusCode
	}
	if s := status(); s != http.StatusServiceUnavailable {
		t.Fatalf("before = %d", s)
	}
	c, err := net.Dial("tcp", addr[port])
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	fmt.Fprint(c, "x\n")
	if _, err := bufio.NewReader(c).ReadString('\n'); err != nil {
		t.Fatal(err)
	}
	if s := status(); s != http.StatusOK {
		t.Fatalf("after = %d", s)
	}
}

func TestConfigIsChecked(t *testing.T) {
	for _, cfg := range []Config{{}, {Ports: []int{80}}} {
		if err := Run(context.Background(), cfg); err == nil {
			t.Errorf("%+v accepted", cfg)
		}
	}
	if p, err := ParsePorts("3000, 8080"); err != nil || len(p) != 2 || p[1] != 8080 {
		t.Errorf("ports = %v, %v", p, err)
	}
	for _, bad := range []string{"0", "70000", "x"} {
		if _, err := ParsePorts(bad); err == nil {
			t.Errorf("%q accepted", bad)
		}
	}
}

// A deployment takes the container away and brings another: whoever comes in between waits, but not for long.
func TestGraceCoversTheReplacementOfTheTarget(t *testing.T) {
	l, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	port := l.Addr().(*net.TCPAddr).Port
	answer := func(l net.Listener) {
		for {
			c, err := l.Accept()
			if err != nil {
				return
			}
			fmt.Fprint(c, "ok\n")
			c.Close()
		}
	}
	go answer(l)
	addr, _, _ := start(t, Config{Ports: []int{port}, Target: "127.0.0.1", Grace: 1500 * time.Millisecond, Drain: time.Second})
	ask := func() (string, time.Duration) {
		start := time.Now()
		c, err := net.Dial("tcp", addr[port])
		if err != nil {
			t.Fatal(err)
		}
		defer c.Close()
		_ = c.SetReadDeadline(time.Now().Add(6 * time.Second))
		b, _ := io.ReadAll(c)
		return string(b), time.Since(start)
	}
	if got, _ := ask(); got != "ok\n" {
		t.Fatalf("got %q", got)
	}
	l.Close()
	time.AfterFunc(600*time.Millisecond, func() {
		if l, err := net.Listen("tcp", fmt.Sprintf("127.0.0.1:%d", port)); err == nil {
			go answer(l)
			time.AfterFunc(800*time.Millisecond, func() { l.Close() })
		}
	})
	if got, _ := ask(); got != "ok\n" {
		t.Fatalf("got %q while the target was replaced", got)
	}
	time.Sleep(time.Second)
	if got, took := ask(); got != "" || took < time.Second || took > 5*time.Second {
		t.Fatalf("got %q after %s from a target that is gone", got, took)
	}
}

// A request that arrives before the application exists is answered once it does, one whose sender left is dropped, and once the application
// was there its absence is an error again.
func TestHoldsConnectionsUntilTheTargetIsThere(t *testing.T) {
	free, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	port := free.Addr().(*net.TCPAddr).Port
	free.Close()
	addr, _, _ := start(t, Config{Ports: []int{port}, Target: "127.0.0.1", Hold: 20 * time.Second, Drain: time.Second})
	dial := func(request string) net.Conn {
		c, err := net.Dial("tcp", addr[port])
		if err != nil {
			t.Fatal(err)
		}
		fmt.Fprint(c, request)
		return c
	}
	waiting, left := dial("patient\n"), dial("impatient\n")
	defer waiting.Close()
	time.Sleep(300 * time.Millisecond)
	left.Close()
	time.Sleep(600 * time.Millisecond)

	l, err := net.Listen("tcp", fmt.Sprintf("127.0.0.1:%d", port))
	if err != nil {
		t.Fatal(err)
	}
	seen := make(chan string, 4)
	go func() {
		for {
			c, err := l.Accept()
			if err != nil {
				return
			}
			line, _ := bufio.NewReader(c).ReadString('\n')
			seen <- line
			fmt.Fprint(c, "ok\n")
			c.Close()
		}
	}()
	_ = waiting.SetReadDeadline(time.Now().Add(5 * time.Second))
	if got, err := bufio.NewReader(waiting).ReadString('\n'); got != "ok\n" {
		t.Fatalf("got %q, %v", got, err)
	}
	time.Sleep(600 * time.Millisecond)
	if len(seen) != 1 || <-seen != "patient\n" {
		t.Fatal("only the request of the client that waited may arrive")
	}

	// The application goes away. Without a grace its absence is an error at once.
	l.Close()
	late := dial("late\n")
	defer late.Close()
	_ = late.SetReadDeadline(time.Now().Add(4 * time.Second))
	if _, err := io.ReadAll(late); err != nil && errors.Is(err, os.ErrDeadlineExceeded) {
		t.Fatal("a target that was there once must not hold connections any more")
	}
}
