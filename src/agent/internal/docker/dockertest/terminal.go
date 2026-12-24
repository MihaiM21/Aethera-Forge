package dockertest

import (
	"context"
	"fmt"
	"io"
	"sync"

	"github.com/mihaim21/aethera-forge/agent/internal/docker"
)

// FakeTerminal is a scripted TTY: Print is the program's output, Typed what was written to it.
type FakeTerminal struct {
	r *io.PipeReader
	w *io.PipeWriter

	mu         sync.Mutex
	typed      []byte
	cols, rows uint
	code       int
	closed     bool
}

func (t *FakeTerminal) Read(p []byte) (int, error) { return t.r.Read(p) }

func (t *FakeTerminal) Write(p []byte) (int, error) {
	t.mu.Lock()
	defer t.mu.Unlock()
	t.typed = append(t.typed, p...)
	return len(p), nil
}

// Close implements docker.Terminal.
func (t *FakeTerminal) Close() error {
	t.mu.Lock()
	t.closed = true
	t.mu.Unlock()
	return t.w.Close()
}

// Resize implements docker.Terminal.
func (t *FakeTerminal) Resize(_ context.Context, columns, rows uint) error {
	t.mu.Lock()
	defer t.mu.Unlock()
	t.cols, t.rows = columns, rows
	return nil
}

// ExitCode implements docker.Terminal.
func (t *FakeTerminal) ExitCode(context.Context) int {
	t.mu.Lock()
	defer t.mu.Unlock()
	return t.code
}

// Print makes the program write s; it blocks until it is read.
func (t *FakeTerminal) Print(s string) { _, _ = t.w.Write([]byte(s)) }

// Exit ends the program.
func (t *FakeTerminal) Exit(code int) {
	t.mu.Lock()
	t.code = code
	t.mu.Unlock()
	_ = t.w.Close()
}

// Typed is everything written to the terminal.
func (t *FakeTerminal) Typed() string {
	t.mu.Lock()
	defer t.mu.Unlock()
	return string(t.typed)
}

// Size is the last size set by Resize.
func (t *FakeTerminal) Size() (uint, uint) {
	t.mu.Lock()
	defer t.mu.Unlock()
	return t.cols, t.rows
}

// Closed reports whether the agent closed the terminal.
func (t *FakeTerminal) Closed() bool {
	t.mu.Lock()
	defer t.mu.Unlock()
	return t.closed
}

// ContainerTerminal records the spec and returns a FakeTerminal.
func (f *Fake) ContainerTerminal(_ context.Context, spec docker.TerminalSpec) (docker.Terminal, error) {
	f.mu.Lock()
	defer f.mu.Unlock()
	f.call("ContainerTerminal %s", spec.Container)
	if f.find(spec.Container) == nil {
		return nil, fmt.Errorf("%w: container %s", docker.ErrNotFound, spec.Container)
	}
	r, w := io.Pipe()
	f.terminal, f.terminalSpec = &FakeTerminal{r: r, w: w}, spec
	return f.terminal, nil
}

// Terminal is the last terminal started, nil before the first.
func (f *Fake) Terminal() *FakeTerminal {
	f.mu.Lock()
	defer f.mu.Unlock()
	return f.terminal
}

// TerminalSpec is the spec of the last terminal started.
func (f *Fake) TerminalSpec() docker.TerminalSpec {
	f.mu.Lock()
	defer f.mu.Unlock()
	return f.terminalSpec
}
