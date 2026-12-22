"use client";

import { useAuth } from "@/lib/auth/auth-context";
import { resourcesApi } from "@/lib/resources/api";
import { serversApi } from "@/lib/servers/api";
import { formatBytes, toNum } from "@/lib/servers/format";
import type { ServerCapacity } from "@/lib/servers/types";
import { usePolled } from "@/lib/servers/use-polled";

export type ConnectionState =
  | "connecting"
  | "connected"
  | "reconnecting"
  | "unavailable";

export type StatusBarMetric = {
  percent: number;
  detail: string;
};

export type StatusBarUsage = {
  serverCount: number;
  cpu: StatusBarMetric | null;
  memory: StatusBarMetric | null;
  disk: StatusBarMetric | null;
};

export type ConnectionStatus = {
  state: ConnectionState;
  /** Servers known to the control plane. `null` until the data exists. */
  servers: number | null;
  /** Jobs currently running. `null` until the data exists. */
  jobsRunning: number | null;
  /** Running control plane version. `null` until the data exists. */
  version: string | null;
  /** Aggregated live host usage across servers with recent metrics. */
  usage?: StatusBarUsage | null;
};

const COUNT_POLL_MS = 10_000;

function clampPercent(value: number): number {
  if (!Number.isFinite(value)) return 0;
  return Math.max(0, Math.min(100, value));
}

/**
 * Aggregates live CPU, memory and disk usage from `/servers/capacity` across active servers that reported a sample.
 * CPU is core-weighted when core counts are known; memory and disk sum used/total bytes directly.
 */
export function summarizeClusterUsage(capacities: ServerCapacity[]): StatusBarUsage | null {
  const reporting = capacities.filter((c) => c.usage != null);
  if (reporting.length === 0) return null;

  let cpuWeightedSum = 0;
  let cpuWeight = 0;
  let cpuFallbackSum = 0;
  let cpuFallbackCount = 0;
  const cpuDetails: string[] = [];

  let memUsed = 0;
  let memTotal = 0;
  let diskUsed = 0;
  let diskTotal = 0;

  for (const c of reporting) {
    const u = c.usage!;
    const cpu = toNum(u.cpuPercent);
    const cores = toNum(c.cores);
    if (cpu !== null) {
      const clamped = clampPercent(cpu);
      if (cores !== null && cores > 0) {
        cpuWeightedSum += clamped * cores;
        cpuWeight += cores;
      } else {
        cpuFallbackSum += clamped;
        cpuFallbackCount += 1;
      }
      cpuDetails.push(`${c.name}: ${Math.round(clamped)}%`);
    }

    const mu = toNum(u.memoryUsedBytes);
    const mt = toNum(u.memoryTotalBytes);
    if (mu !== null && mt !== null && mt > 0) {
      memUsed += mu;
      memTotal += mt;
    }

    const du = toNum(u.diskUsedBytes);
    const dt = toNum(u.diskTotalBytes);
    if (du !== null && dt !== null && dt > 0) {
      diskUsed += du;
      diskTotal += dt;
    }
  }

  let cpuPercent: number | null = null;
  if (cpuWeight > 0) cpuPercent = clampPercent(cpuWeightedSum / cpuWeight);
  else if (cpuFallbackCount > 0) cpuPercent = clampPercent(cpuFallbackSum / cpuFallbackCount);

  const serverLabel = reporting.length === 1 ? reporting[0].name : `${reporting.length} servers`;
  const cpu: StatusBarMetric | null =
    cpuPercent === null
      ? null
      : {
          percent: cpuPercent,
          detail:
            reporting.length === 1
              ? `CPU ${Math.round(cpuPercent)}% on ${serverLabel}`
              : `CPU ${Math.round(cpuPercent)}% across ${serverLabel} (${cpuDetails.join(", ")})`,
        };

  const memory: StatusBarMetric | null =
    memTotal > 0
      ? {
          percent: clampPercent((memUsed / memTotal) * 100),
          detail: `RAM ${formatBytes(memUsed)} / ${formatBytes(memTotal)} (${Math.round(clampPercent((memUsed / memTotal) * 100))}%) across ${serverLabel}`,
        }
      : null;

  const disk: StatusBarMetric | null =
    diskTotal > 0
      ? {
          percent: clampPercent((diskUsed / diskTotal) * 100),
          detail: `Disk ${formatBytes(diskUsed)} / ${formatBytes(diskTotal)} (${Math.round(clampPercent((diskUsed / diskTotal) * 100))}%) across ${serverLabel}`,
        }
      : null;

  if (!cpu && !memory && !disk) return null;
  return { serverCount: reporting.length, cpu, memory, disk };
}

/**
 * What the status bar shows. "connected" means the last `GET /auth/me` succeeded and "unavailable" that the control plane
 * could not be reached (spec section 44, "Control plane unavailable"). The counts and usage are polled while signed in; a failed poll
 * leaves the previous value (or `null`) instead of showing a wrong zero.
 */
export function useConnectionStatus(): ConnectionStatus {
  const { status } = useAuth();
  const signedIn = status === "authenticated";
  const capacity = usePolled(async (signal) => await serversApi.capacity({ signal }), "bar-capacity", {
    intervalMs: COUNT_POLL_MS,
    enabled: signedIn,
  });
  const jobs = usePolled(async (signal) => (await resourcesApi.jobs.list({ limit: 100, status: "running" }, { signal })).items.length, "bar-jobs", {
    intervalMs: COUNT_POLL_MS,
    enabled: signedIn,
  });
  const version = usePolled(async (signal) => (await resourcesApi.system.version({ signal })).current, "bar-version", {
    intervalMs: null,
    enabled: signedIn,
  });
  switch (status) {
    case "authenticated": {
      const list = capacity.data ?? null;
      return {
        state: "connected",
        servers: list ? list.length : null,
        jobsRunning: jobs.data ?? null,
        version: version.data ?? null,
        usage: list ? summarizeClusterUsage(list) : null,
      };
    }
    case "unavailable":
      return { state: "unavailable", servers: null, jobsRunning: null, version: null, usage: null };
    default:
      return { state: "connecting", servers: null, jobsRunning: null, version: null, usage: null };
  }
}
