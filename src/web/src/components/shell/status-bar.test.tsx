import * as React from "react";
import { describe, expect, it } from "vitest";
import { render, screen } from "@testing-library/react";
import { StatusBarView } from "./status-bar";
import { summarizeClusterUsage } from "@/hooks/use-connection-status";
import type { ServerCapacity } from "@/lib/servers/types";

function cap(overrides: Partial<ServerCapacity> = {}): ServerCapacity {
  return {
    serverId: "s1",
    name: "local",
    lifecycle: "active",
    roles: ["master"],
    connected: true,
    cores: 4,
    memoryBytes: 8 * 1024 ** 3,
    diskBytes: 100 * 1024 ** 3,
    usage: {
      cpuPercent: 25,
      memoryUsedBytes: 2 * 1024 ** 3,
      memoryTotalBytes: 8 * 1024 ** 3,
      diskUsedBytes: 40 * 1024 ** 3,
      diskTotalBytes: 100 * 1024 ** 3,
      observedAt: "2026-12-22T12:00:00Z",
    },
    reservations: { cpuCores: 0, memoryBytes: 0 },
    limits: { cpuCores: 0, memoryBytes: 0 },
    committed: { cpuCores: 0, memoryBytes: 0 },
    free: { cpuCores: 4, memoryBytes: 8 * 1024 ** 3, diskBytes: 60 * 1024 ** 3 },
    workloadCount: 0,
    overCommitted: false,
    warnings: [],
    ...overrides,
  };
}

describe("StatusBarView", () => {
  it("renders a 0.x version with the beta warning badge", () => {
    render(<StatusBarView status={{ state: "connected", servers: 2, jobsRunning: 0, version: "0.2.5" }} />);
    expect(screen.getByText("v0.2.5")).toBeInTheDocument();
    const beta = screen.getByText("beta");
    expect(beta).toBeInTheDocument();
    expect(beta).toHaveAttribute(
      "title",
      "Aethera 0.x is beta: the API and the configuration may change. Back up before updating.",
    );
  });

  it("renders a 1.0+ version without the beta badge", () => {
    render(<StatusBarView status={{ state: "connected", servers: 1, jobsRunning: 0, version: "1.0.0" }} />);
    expect(screen.getByText("v1.0.0")).toBeInTheDocument();
    expect(screen.queryByText("beta")).not.toBeInTheDocument();
  });

  it("handles 0.0.0-dev as beta and 1.0.0-beta.1 without the 0.x beta badge", () => {
    const { rerender } = render(
      <StatusBarView status={{ state: "connected", servers: 1, jobsRunning: 0, version: "0.0.0-dev" }} />,
    );
    expect(screen.getByText("v0.0.0-dev")).toBeInTheDocument();
    expect(screen.getByText("beta")).toBeInTheDocument();

    rerender(<StatusBarView status={{ state: "connected", servers: 1, jobsRunning: 0, version: "1.0.0-beta.1" }} />);
    expect(screen.getByText("v1.0.0-beta.1")).toBeInTheDocument();
    expect(screen.queryByText("beta")).not.toBeInTheDocument();
  });

  it("strips a leading v and trims whitespace", () => {
    const { rerender } = render(
      <StatusBarView status={{ state: "connected", servers: null, jobsRunning: null, version: " v0.2.5 " }} />,
    );
    expect(screen.getByText("v0.2.5")).toBeInTheDocument();
    expect(screen.queryByText(/vv/)).not.toBeInTheDocument();
    expect(screen.getByText("beta")).toBeInTheDocument();

    rerender(<StatusBarView status={{ state: "connected", servers: null, jobsRunning: null, version: "V2.1.0" }} />);
    expect(screen.getByText("v2.1.0")).toBeInTheDocument();
    expect(screen.queryByText("beta")).not.toBeInTheDocument();
  });

  it("omits the version and beta badge when version is null or blank", () => {
    const { rerender } = render(
      <StatusBarView status={{ state: "connected", servers: 1, jobsRunning: 0, version: null }} />,
    );
    expect(screen.queryByText("beta")).not.toBeInTheDocument();
    expect(screen.queryByText(/^v/i)).not.toBeInTheDocument();

    rerender(<StatusBarView status={{ state: "unavailable", servers: null, jobsRunning: null, version: "   " }} />);
    expect(screen.queryByText("beta")).not.toBeInTheDocument();
    expect(screen.queryByText(/^v/i)).not.toBeInTheDocument();

    rerender(<StatusBarView status={{ state: "unavailable", servers: null, jobsRunning: null, version: "v" }} />);
    expect(screen.queryByText("beta")).not.toBeInTheDocument();
    expect(screen.queryByText(/^v/i)).not.toBeInTheDocument();
  });

  it("renders CPU, RAM and disk usage meters linking to /servers when connected", () => {
    render(
      <StatusBarView
        status={{
          state: "connected",
          servers: 2,
          jobsRunning: 1,
          version: "0.2.6",
          usage: {
            serverCount: 2,
            cpu: { percent: 34, detail: "CPU 34% across 2 servers" },
            memory: { percent: 78, detail: "RAM 12.5 GiB / 16 GiB (78%) across 2 servers" },
            disk: { percent: 93, detail: "Disk 93 GiB / 100 GiB (93%) across 2 servers" },
          },
        }}
      />,
    );
    expect(screen.getByRole("link", { name: "Open servers capacity" })).toHaveAttribute("href", "/servers");
    expect(screen.getByRole("meter", { name: "CPU usage" })).toHaveAttribute("aria-valuenow", "34");
    expect(screen.getByRole("meter", { name: "RAM usage" })).toHaveAttribute("aria-valuenow", "78");
    expect(screen.getByRole("meter", { name: "DSK usage" })).toHaveAttribute("aria-valuenow", "93");
    expect(screen.getByText("34%")).toBeInTheDocument();
    expect(screen.getByText("78%")).toHaveClass("text-warning");
    expect(screen.getByText("93%")).toHaveClass("text-danger");
  });

  it("hides usage meters when unavailable", () => {
    render(
      <StatusBarView
        status={{
          state: "unavailable",
          servers: null,
          jobsRunning: null,
          version: null,
          usage: {
            serverCount: 1,
            cpu: { percent: 50, detail: "CPU 50%" },
            memory: null,
            disk: null,
          },
        }}
      />,
    );
    expect(screen.queryByRole("meter", { name: "CPU usage" })).not.toBeInTheDocument();
  });
});

describe("summarizeClusterUsage", () => {
  it("returns null when no server has a usage sample", () => {
    expect(summarizeClusterUsage([cap({ usage: null })])).toBeNull();
  });

  it("computes core-weighted CPU and summed memory/disk usage across servers", () => {
    const summary = summarizeClusterUsage([
      cap({
        serverId: "s1",
        name: "master",
        cores: 2,
        usage: {
          cpuPercent: 10,
          memoryUsedBytes: 2 * 1024 ** 3,
          memoryTotalBytes: 4 * 1024 ** 3,
          diskUsedBytes: 20 * 1024 ** 3,
          diskTotalBytes: 50 * 1024 ** 3,
          observedAt: "2026-12-22T12:00:00Z",
        },
      }),
      cap({
        serverId: "s2",
        name: "worker-1",
        cores: 6,
        usage: {
          cpuPercent: 50,
          memoryUsedBytes: 6 * 1024 ** 3,
          memoryTotalBytes: 12 * 1024 ** 3,
          diskUsedBytes: 30 * 1024 ** 3,
          diskTotalBytes: 150 * 1024 ** 3,
          observedAt: "2026-12-22T12:00:00Z",
        },
      }),
    ]);
    expect(summary).not.toBeNull();
    expect(summary?.serverCount).toBe(2);
    // (10*2 + 50*6) / 8 = 320 / 8 = 40
    expect(Math.round(summary!.cpu!.percent)).toBe(40);
    // 8 GiB / 16 GiB = 50%
    expect(Math.round(summary!.memory!.percent)).toBe(50);
    // 50 GiB / 200 GiB = 25%
    expect(Math.round(summary!.disk!.percent)).toBe(25);
    expect(summary!.cpu!.detail).toContain("master: 10%");
    expect(summary!.cpu!.detail).toContain("worker-1: 50%");
  });
});
