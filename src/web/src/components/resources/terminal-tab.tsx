"use client";

import "@xterm/xterm/css/xterm.css";
import * as React from "react";
import { Button } from "@/components/ui/button";
import { NativeSelect, SectionTitle } from "@/components/servers/common";

type Status = "idle" | "connecting" | "open" | "closed";

type ServerMessage =
  | { type: "ready"; container: string; containers: string[] }
  | { type: "exit"; code: number; error: string | null };

/** The address of the terminal WebSocket (ADR 0016), on the same origin as the page. */
export function terminalUrl(location: Pick<Location, "protocol" | "host">, workloadId: string, columns: number, rows: number, container?: string) {
  const query = new URLSearchParams({ columns: String(columns), rows: String(rows) });
  if (container) query.set("container", container);
  const scheme = location.protocol === "https:" ? "wss:" : "ws:";
  return `${scheme}//${location.host}/hubs/terminal/${encodeURIComponent(workloadId)}?${query}`;
}

/**
 * A shell in a running container. Nothing is opened until the button is pressed: opening is an audited action, not a way of
 * looking at a page. The API decides who may; this only hides what would be refused.
 */
export function TerminalTab({ workloadId }: { workloadId: string }) {
  const screen = React.useRef<HTMLDivElement>(null);
  const session = React.useRef<(() => void) | null>(null);
  const [status, setStatus] = React.useState<Status>("idle");
  const [message, setMessage] = React.useState("");
  const [containers, setContainers] = React.useState<string[]>([]);
  const [container, setContainer] = React.useState("");

  const disconnect = React.useCallback(() => {
    session.current?.();
    session.current = null;
  }, []);
  React.useEffect(() => disconnect, [disconnect]);

  async function connect(target: string) {
    disconnect();
    setStatus("connecting");
    setMessage("");
    let cancelled = false;
    session.current = () => {
      cancelled = true;
    };

    // Loaded on demand: the emulator needs a browser, and most visits never open it.
    const [{ Terminal }, { FitAddon }] = await Promise.all([import("@xterm/xterm"), import("@xterm/addon-fit")]);
    if (cancelled || !screen.current) return;

    const terminal = new Terminal({
      cursorBlink: true,
      fontSize: 13,
      fontFamily: "var(--font-geist-mono), ui-monospace, monospace",
      scrollback: 5000,
      theme: { background: "#0b0b0c", foreground: "#e6e6e6", cursor: "#b8f26b", selectionBackground: "#3a4a22" },
    });
    const fit = new FitAddon();
    terminal.loadAddon(fit);
    screen.current.replaceChildren();
    terminal.open(screen.current);
    fit.fit();

    const socket = new WebSocket(terminalUrl(window.location, workloadId, terminal.cols, terminal.rows, target || undefined));
    socket.binaryType = "arraybuffer";
    const encoder = new TextEncoder();
    const send = (data: string | Uint8Array<ArrayBuffer>) => {
      if (socket.readyState === WebSocket.OPEN) socket.send(data);
    };
    let ended = false;

    socket.onmessage = (event: MessageEvent<string | ArrayBuffer>) => {
      if (typeof event.data !== "string") {
        terminal.write(new Uint8Array(event.data));
        return;
      }
      const control = JSON.parse(event.data) as ServerMessage;
      if (control.type === "ready") {
        setContainers(control.containers);
        setContainer(control.container);
        setStatus("open");
        terminal.focus();
      } else if (control.type === "exit") {
        ended = true;
        setStatus("closed");
        setMessage(control.error ?? `The shell exited with code ${control.code}.`);
      }
    };
    socket.onclose = () => {
      if (ended) return;
      setStatus("closed");
      setMessage("The connection was closed.");
    };

    terminal.onData((data) => send(encoder.encode(data)));
    terminal.onResize(({ cols, rows }) => send(JSON.stringify({ type: "resize", columns: cols, rows })));
    const observer = typeof ResizeObserver === "undefined" ? null : new ResizeObserver(() => fit.fit());
    observer?.observe(screen.current);

    session.current = () => {
      observer?.disconnect();
      socket.onmessage = null;
      socket.onclose = null;
      socket.close();
      terminal.dispose();
    };
  }

  const busy = status === "connecting";
  return (
    <div className="flex flex-col gap-4">
      <SectionTitle
        index="01"
        actions={
          <div className="flex items-center gap-2">
            {containers.length > 1 && (
              <>
                <label htmlFor="terminal-container" className="sr-only">
                  Container
                </label>
                <NativeSelect id="terminal-container" value={container} onChange={(e) => void connect(e.target.value)} className="w-56">
                  {containers.map((c) => (
                    <option key={c} value={c}>
                      {c.slice(0, 24)}
                    </option>
                  ))}
                </NativeSelect>
              </>
            )}
            {status === "open" ? (
              <Button
                size="sm"
                variant="outline"
                onClick={() => {
                  disconnect();
                  setStatus("closed");
                  setMessage("Closed.");
                }}
              >
                Close
              </Button>
            ) : (
              <Button size="sm" disabled={busy} onClick={() => void connect(container)}>
                {busy ? "Connecting…" : status === "closed" ? "Open again" : "Open terminal"}
              </Button>
            )}
          </div>
        }
      >
        Terminal
      </SectionTitle>
      {status === "idle" && (
        <p className="border border-dashed border-border px-4 py-6 text-center text-sm text-muted-foreground">
          Opens a shell inside the running container. Who opened it and when is recorded in the audit log; what is typed is not.
        </p>
      )}
      {message && (
        <p role="status" className="border border-dashed border-border px-3 py-2 text-xs">
          {message}
        </p>
      )}
      <div ref={screen} data-testid="terminal-screen" className={status === "idle" ? "hidden" : "h-[28rem] border border-border bg-[#0b0b0c] p-2"} />
    </div>
  );
}
