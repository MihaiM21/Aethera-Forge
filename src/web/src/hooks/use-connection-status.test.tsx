import * as React from "react";
import { describe, expect, it, vi, beforeEach } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";

let authStatus = "authenticated";
vi.mock("@/lib/auth/auth-context", () => ({ useAuth: () => ({ status: authStatus }) }));

const serversCapacity = vi.fn();
const jobsList = vi.fn();
const systemVersion = vi.fn();
vi.mock("@/lib/servers/api", () => ({ serversApi: { capacity: (...a: unknown[]) => serversCapacity(...a) } }));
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
    serversCapacity.mockReset();
    jobsList.mockReset();
    systemVersion.mockReset();
  });

  it("reports the real number of servers, running jobs, running version, and aggregated usage once signed in", async () => {
    serversCapacity.mockResolvedValue([
      {
        serverId: "s1",
        name: "local",
        cores: 4,
        usage: {
          cpuPercent: 25,
          memoryUsedBytes: 2 * 1024 ** 3,
          memoryTotalBytes: 8 * 1024 ** 3,
          diskUsedBytes: 20 * 1024 ** 3,
          diskTotalBytes: 100 * 1024 ** 3,
        },
      },
      { serverId: "s2", name: "worker-1", cores: 4, usage: null },
      { serverId: "s3", name: "worker-2", cores: 4, usage: null },
    ]);
    jobsList.mockResolvedValue({ items: [{}], nextCursor: null });
    systemVersion.mockResolvedValue({ current: "0.2.5" });
    render(<Probe />);
    await waitFor(() =>
      expect(JSON.parse(screen.getByTestId("s").textContent!)).toEqual({
        state: "connected",
        servers: 3,
        jobsRunning: 1,
        version: "0.2.5",
        usage: {
          serverCount: 1,
          cpu: { percent: 25, detail: "CPU 25% on local" },
          memory: { percent: 25, detail: "RAM 2.0 GiB / 8.0 GiB (25%) across local" },
          disk: { percent: 20, detail: "Disk 20.0 GiB / 100 GiB (20%) across local" },
        },
      }),
    );
    expect(jobsList).toHaveBeenCalledWith(expect.objectContaining({ status: "running" }), expect.anything());
    expect(systemVersion).toHaveBeenCalledTimes(1);
  });

  it("never shows a made-up zero or stale package version: failing counts and version stay null", async () => {
    serversCapacity.mockRejectedValue(new Error("down"));
    jobsList.mockRejectedValue(new Error("down"));
    systemVersion.mockRejectedValue(new Error("down"));
    render(<Probe />);
    await waitFor(() => expect(serversCapacity).toHaveBeenCalled());
    await waitFor(() => expect(systemVersion).toHaveBeenCalled());
    expect(JSON.parse(screen.getByTestId("s").textContent!)).toEqual({
      state: "connected",
      servers: null,
      jobsRunning: null,
      version: null,
      usage: null,
    });
  });

  it("keeps servers and jobs counts when only system.version fails", async () => {
    serversCapacity.mockResolvedValue([{ serverId: "s1", name: "a", usage: null }, { serverId: "s2", name: "b", usage: null }]);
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
        usage: null,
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
      usage: null,
    });
    expect(serversCapacity).not.toHaveBeenCalled();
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
      usage: null,
    });
    expect(serversCapacity).not.toHaveBeenCalled();
    expect(jobsList).not.toHaveBeenCalled();
    expect(systemVersion).not.toHaveBeenCalled();
  });
});
