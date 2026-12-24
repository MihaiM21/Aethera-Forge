package docker

import (
	"context"
	"io"
	"time"

	"github.com/docker/docker/api/types/container"
)

// TerminalSpec is one program to run with a TTY inside a container.
type TerminalSpec struct {
	Container     string
	Argv          []string
	Env           []string
	Columns, Rows uint
}

// Terminal is a live process behind a pseudo terminal: Read returns what it
// prints, Write is what the person types.
type Terminal interface {
	io.ReadWriteCloser
	Resize(ctx context.Context, columns, rows uint) error
	// ExitCode is meaningful after Read returned an error.
	ExitCode(ctx context.Context) int
}

type sdkTerminal struct {
	s      *SDK
	execID string
	read   io.Reader
	write  io.Writer
	close  func()
}

func (t *sdkTerminal) Read(p []byte) (int, error)  { return t.read.Read(p) }
func (t *sdkTerminal) Write(p []byte) (int, error) { return t.write.Write(p) }

func (t *sdkTerminal) Resize(ctx context.Context, columns, rows uint) error {
	return mapErr(t.s.cli.ContainerExecResize(ctx, t.execID, container.ResizeOptions{Width: columns, Height: rows}))
}

// Close ends the process. The Docker API has no "kill exec": Ctrl-C and Ctrl-D
// end an ordinary shell, and killExec takes care of it where the agent can see
// the process.
func (t *sdkTerminal) Close() error {
	_, _ = t.write.Write([]byte{3, 4})
	t.s.killExec(t.execID)
	t.close()
	return nil
}

func (t *sdkTerminal) ExitCode(ctx context.Context) int {
	for i := 0; i < 20; i++ {
		ins, err := t.s.cli.ContainerExecInspect(ctx, t.execID)
		if err != nil {
			return -1
		}
		if !ins.Running {
			return ins.ExitCode
		}
		select {
		case <-ctx.Done():
			return -1
		case <-time.After(50 * time.Millisecond):
		}
	}
	return -1
}

// ContainerTerminal implements API with the Docker exec API and a TTY.
func (s *SDK) ContainerTerminal(ctx context.Context, spec TerminalSpec) (Terminal, error) {
	size := &[2]uint{spec.Rows, spec.Columns}
	created, err := s.cli.ContainerExecCreate(ctx, spec.Container, container.ExecOptions{
		Cmd: spec.Argv, Env: spec.Env, Tty: true, ConsoleSize: size,
		AttachStdin: true, AttachStdout: true, AttachStderr: true,
	})
	if err != nil {
		return nil, mapErr(err)
	}
	att, err := s.cli.ContainerExecAttach(ctx, created.ID, container.ExecAttachOptions{Tty: true, ConsoleSize: size})
	if err != nil {
		return nil, mapErr(err)
	}
	return &sdkTerminal{s: s, execID: created.ID, read: att.Reader, write: att.Conn, close: att.Close}, nil
}
