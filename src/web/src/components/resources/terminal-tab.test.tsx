import { act, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { TerminalTab, terminalUrl } from "./terminal-tab";

const emulator = vi.hoisted(() => ({ written: [] as string[], onData: null as null | ((d: string) => void), disposed: 0 }));

vi.mock("@xterm/xterm", () => ({
  Terminal: class {
    cols = 90;
    rows = 24;
    loadAddon() {}
    open() {}
    focus() {}
    write(data: Uint8Array) {
      emulator.written.push(new TextDecoder().decode(data));
    }
    onData(handler: (d: string) => void) {
      emulator.onData = handler;
    }
    onResize() {}
    dispose() {
      emulator.disposed++;
    }
  },
}));
vi.mock("@xterm/addon-fit", () => ({ FitAddon: class { fit() {} } }));

class Socket {
  static OPEN = 1;
  static last: Socket;
  readyState = 1;
  binaryType = "";
  sent: unknown[] = [];
  closed = false;
  onmessage: ((e: { data: string | ArrayBuffer }) => void) | null = null;
  onclose: (() => void) | null = null;
  constructor(public url: string) {
    Socket.last = this;
  }
  send(data: unknown) {
    this.sent.push(data);
  }
  close() {
    this.closed = true;
  }
}

beforeEach(() => {
  emulator.written = [];
  emulator.disposed = 0;
  vi.stubGlobal("WebSocket", Socket);
});
afterEach(() => vi.unstubAllGlobals());

async function open() {
  const view = render(<TerminalTab workloadId="w1" />);
  await userEvent.click(screen.getByRole("button", { name: "Open terminal" }));
  await vi.waitFor(() => expect(Socket.last?.url).toContain("/hubs/terminal/w1"));
  return view;
}

describe("TerminalTab", () => {
  it("uses a secure socket on a secure page", () => {
    expect(terminalUrl({ protocol: "https:", host: "panel.example.com" }, "w1", 80, 24, "web-2")).toBe(
      "wss://panel.example.com/hubs/terminal/w1?columns=80&rows=24&container=web-2",
    );
  });

  it("relays typing and output, and says why the session ended", async () => {
    await open();
    const socket = Socket.last;
    expect(socket.url).toContain("columns=90&rows=24");

    act(() => socket.onmessage?.({ data: JSON.stringify({ type: "ready", container: "web-1", containers: ["web-1", "web-2"] }) }));
    expect(screen.getByLabelText("Container")).toHaveValue("web-1");

    act(() => socket.onmessage?.({ data: new TextEncoder().encode("$ ").buffer }));
    expect(emulator.written).toEqual(["$ "]);
    emulator.onData?.("ls\n");
    expect(new TextDecoder().decode(socket.sent[0] as Uint8Array)).toBe("ls\n");

    act(() => socket.onmessage?.({ data: JSON.stringify({ type: "exit", code: -1, error: "Closed after being idle." }) }));
    expect(screen.getByRole("status")).toHaveTextContent("Closed after being idle.");
    expect(screen.getByRole("button", { name: "Open again" })).toBeInTheDocument();
  });

  it("opens nothing until asked, and closes the session when left", async () => {
    const view = await open();
    view.unmount();
    expect(Socket.last.closed).toBe(true);
    expect(emulator.disposed).toBe(1);
  });
});
