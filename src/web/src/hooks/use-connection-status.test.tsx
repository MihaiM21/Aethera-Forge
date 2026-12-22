import * as React from "react";
import { describe, expect, it, vi, beforeEach } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";

let authStatus = "authenticated";
vi.mock("@/lib/auth/auth-context", () => ({ useAuth: () => ({ status: authStatus }) }));

const serversList = vi.fn();
const jobsList = vi.fn();
const systemVersion = vi.fn();
vi.mock("@/lib/servers/api", () => ({ serversApi: { list: (...a: unknown[]) => serversList(...a) } }));
vi.mock("@/lib/resources/api", () => ({
  resourcesApi: {
    jobs: { list: (...a: unknown[]) => jobsList(...a) },
    system: { version: (...a: unknown[]) => systemVersion(...a) },
  },
}));

import { useConnectionStatus } from "./use-connection-status";

function Probe() {
  const s = useConnectionStatus();
  return <p data-testid="s">{JSON.stringify(s)}</p>;
}

describe("useConnectionStatus", () => {
  beforeEach(() => {
    authStatus = "authenticated";
    serversList.mockReset();
    jobsList.mockReset();
    systemVersion.mockReset();
  });

  it("reports the real number of servers, running jobs, and running version once signed in", async () => {
    serversList.mockResolvedValue({ items: [{}, {}, {}], nextCursor: null });
    jobsList.mockResolvedValue({ items: [{}], nextCursor: null });
    systemVersion.mockResolvedValue({ current: "0.2.5" });
    render(<Probe />);
    await waitFor(() =>
      expect(JSON.parse(screen.getByTestId("s").textContent!)).toEqual({
        state: "connected",
        servers: 3,
        jobsRunning: 1,
        version: "0.2.5",
      }),
    );
    expect(jobsList).toHaveBeenCalledWith(expect.objectContaining({ status: "running" }), expect.anything());
    expect(systemVersion).toHaveBeenCalledTimes(1);
  });

  it("never shows a made-up zero or stale package version: failing counts and version stay null", async () => {
    serversList.mockRejectedValue(new Error("down"));
    jobsList.mockRejectedValue(new Error("down"));
    systemVersion.mockRejectedValue(new Error("down"));
    render(<Probe />);
    await waitFor(() => expect(serversList).toHaveBeenCalled());
    await waitFor(() => expect(systemVersion).toHaveBeenCalled());
    expect(JSON.parse(screen.getByTestId("s").textContent!)).toEqual({
      state: "connected",
      servers: null,
      jobsRunning: null,
      version: null,
    });
  });

  it("keeps servers and jobs counts when only system.version fails", async () => {
    serversList.mockResolvedValue({ items: [{}, {}], nextCursor: null });
    jobsList.mockResolvedValue({ items: [{}], nextCursor: null });
    systemVersion.mockRejectedValue(new Error("version endpoint down"));
    render(<Probe />);
    await waitFor(() => expect(systemVersion).toHaveBeenCalled());
    await waitFor(() =>
      expect(JSON.parse(screen.getByTestId("s").textContent!)).toEqual({
        state: "connected",
        servers: 2,
        jobsRunning: 1,
        version: null,
      }),
    );
  });

  it("does not ask the API before the session exists", async () => {
    authStatus = "loading";
    render(<Probe />);
    expect(JSON.parse(screen.getByTestId("s").textContent!)).toEqual({
      state: "connecting",
      servers: null,
      jobsRunning: null,
      version: null,
    });
    expect(serversList).not.toHaveBeenCalled();
    expect(jobsList).not.toHaveBeenCalled();
    expect(systemVersion).not.toHaveBeenCalled();
  });

  it("returns null version and does not fetch when the control plane is unavailable", () => {
    authStatus = "unavailable";
    render(<Probe />);
    expect(JSON.parse(screen.getByTestId("s").textContent!)).toEqual({
      state: "unavailable",
      servers: null,
      jobsRunning: null,
      version: null,
    });
    expect(serversList).not.toHaveBeenCalled();
    expect(jobsList).not.toHaveBeenCalled();
    expect(systemVersion).not.toHaveBeenCalled();
  });
});
