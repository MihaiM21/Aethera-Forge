"use client";

import * as React from "react";
import Link from "next/link";
import { StatusDot, type Tone } from "@/components/aethera/status-dot";
import { Badge } from "@/components/ui/badge";
import {
  useConnectionStatus,
  type ConnectionStatus,
  type StatusBarMetric,
} from "@/hooks/use-connection-status";
import { cn } from "@/lib/utils";

const plural = (n: number, one: string, many: string) => `${n} ${n === 1 ? one : many}`;

function meterFillClass(percent: number): string {
  if (percent >= 90) return "bg-danger";
  if (percent >= 75) return "bg-warning";
  return "bg-primary";
}

function UsageMicroBar({ label, metric }: { label: string; metric: StatusBarMetric }) {
  const pct = Math.round(metric.percent);
  return (
    <span className="inline-flex items-center gap-1.5" title={metric.detail}>
      <span className="text-muted-foreground">{label}</span>
      <span
        role="meter"
        aria-label={`${label} usage`}
        aria-valuemin={0}
        aria-valuemax={100}
        aria-valuenow={pct}
        className="relative h-1.5 w-12 overflow-hidden border border-border bg-background"
      >
        <span
          className={cn("block h-full transition-[width] duration-300", meterFillClass(metric.percent))}
          style={{ width: `${Math.max(0, Math.min(100, metric.percent))}%` }}
        />
      </span>
      <span className={cn("tabular-nums", pct >= 90 ? "text-danger" : pct >= 75 ? "text-warning" : "text-foreground")}>
        {pct}%
      </span>
    </span>
  );
}

/** Presentational status bar (also used by the /design gallery). */
export function StatusBarView({
  status,
  className,
}: {
  status: ConnectionStatus;
  className?: string;
}) {
  const { state, servers, jobsRunning, usage } = status;
  const cleanVersion = status.version?.trim().replace(/^v/i, "") || null;
  const tone: Tone =
    state === "connected" ? "success" : state === "unavailable" ? "danger" : state === "reconnecting" ? "warning" : "idle";

  let text: React.ReactNode;
  if (state === "unavailable") {
    text = <span className="text-danger">Control plane unavailable</span>;
  } else if (state === "connecting") {
    text = <span>Connecting…</span>;
  } else if (state === "reconnecting") {
    text = <span className="text-warning">Reconnecting…</span>;
  } else {
    text = (
      <>
        <span>Connected</span>
        {servers !== null && (
          <>
            <Sep />
            <span>{plural(servers, "server", "servers")}</span>
          </>
        )}
        {jobsRunning !== null && (
          <span className="hidden items-center gap-1.5 md:flex">
            <Sep />
            <span>{plural(jobsRunning, "job", "jobs")} running</span>
          </span>
        )}
      </>
    );
  }

  const hasUsage = state === "connected" && usage && (usage.cpu || usage.memory || usage.disk);

  return (
    <footer
      data-slot="status-bar"
      className={cn(
        "flex h-[var(--ae-statusbar-height)] shrink-0 items-center justify-between gap-4 border-t border-sidebar-border bg-sidebar px-3 font-mono text-xs text-muted-foreground",
        className,
      )}
    >
      <div
        role="status"
        aria-live="polite"
        className="flex min-w-0 items-center gap-2 whitespace-nowrap"
      >
        <StatusDot
          tone={tone}
          live={state === "connected"}
          label={state === "connected" ? "Connected" : state}
        />
        <span className="flex items-center gap-1.5 truncate">{text}</span>
      </div>

      <div className="flex shrink-0 items-center gap-4">
        {hasUsage && (
          <Link
            href="/servers"
            aria-label="Open servers capacity"
            className="focus-ring hidden items-center gap-3 whitespace-nowrap hover:text-foreground lg:inline-flex"
          >
            {usage.cpu && <UsageMicroBar label="CPU" metric={usage.cpu} />}
            {usage.memory && <UsageMicroBar label="RAM" metric={usage.memory} />}
            {usage.disk && <UsageMicroBar label="DSK" metric={usage.disk} />}
          </Link>
        )}
        {cleanVersion && (
          <span className="hidden shrink-0 items-center gap-1.5 sm:inline-flex">
            v{cleanVersion}
            {/^0\./.test(cleanVersion) && (
              <Badge tone="warning" title="Aethera 0.x is beta: the API and the configuration may change. Back up before updating.">
                beta
              </Badge>
            )}
          </span>
        )}
      </div>
    </footer>
  );
}

function Sep() {
  return (
    <span aria-hidden="true">·</span>
  );
}

export function StatusBar() {
  const status = useConnectionStatus();
  return <StatusBarView status={status} />;
}
