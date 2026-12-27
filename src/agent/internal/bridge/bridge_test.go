package bridge

import (
	"bufio"
	"context"
	"fmt"
	"io"
	"net"
	"net/http"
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
