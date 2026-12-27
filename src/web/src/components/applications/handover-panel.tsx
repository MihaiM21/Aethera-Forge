"use client";

import * as React from "react";
import { FormError } from "@/components/resources/form";
import { ErrorPanel, SectionTitle } from "@/components/servers/common";
import { JobProgress } from "@/components/servers/job-progress";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Skeleton } from "@/components/ui/skeleton";
import { resourcesApi, type ResourcesApi } from "@/lib/resources/api";
import type { Handover } from "@/lib/resources/types";
import { serversApi, type ServersApi } from "@/lib/servers/api";
import { errorMessage } from "@/lib/servers/errors";
import { usePolled } from "@/lib/servers/use-polled";

const STATE: Record<Handover["state"], { tone: "warning" | "success" | "danger"; label: string }> = {
  coolify: { tone: "warning", label: "served by Coolify" },
  aethera: { tone: "success", label: "served by Aethera" },
  unfinished: { tone: "danger", label: "unfinished" },
};

/**
 * Moves the visitors of an application that was imported from Coolify, and back (ADR 0019). The API reads from the server what is possible and
 * why not; this shows it and starts the job.
 */
export function HandoverPanel({ id, api = resourcesApi, servers = serversApi }: { id: string; api?: ResourcesApi; servers?: ServersApi }) {
  const [job, setJob] = React.useState<{ id: string; label: string; running: boolean } | null>(null);
  const status = usePolled((signal) => api.handover.get(id, { signal }), `handover-${id}`, { intervalMs: 30_000 });
  const [leaveData, setLeaveData] = React.useState(false);
  const [pending, setPending] = React.useState(false);
  const [error, setError] = React.useState<string | null>(null);
  const data = status.data;
  const busy = pending || !!job?.running;

  async function start(label: string, action: () => Promise<{ id: string }>) {
    setPending(true);
    setError(null);
    try {
      setJob({ id: (await action()).id, label, running: true });
    } catch (e) {
      setError(errorMessage(e));
      await status.refresh();
    } finally {
      setPending(false);
    }
  }

  return (
    <section aria-labelledby="handover-title" className="grid gap-3 border border-border bg-card p-5">
      <SectionTitle>
        <span id="handover-title">Move from Coolify</span>
      </SectionTitle>
      {status.error && !data && <ErrorPanel error={status.error} title="Could not read the server" onRetry={() => void status.refresh()} />}
      {!data && !status.error && <Skeleton className="h-20 w-full" />}
      {data && (
        <>
          <p className="flex flex-wrap items-center gap-2 text-sm">
            <Badge tone={STATE[data.state].tone}>{STATE[data.state].label}</Badge>
            {data.sites.map((s) => (
              <span key={s} className="break-all font-mono text-xs text-muted-foreground">
                {s}
              </span>
            ))}
          </p>
          <p className="text-xs text-muted-foreground">
            {data.state === "aethera"
              ? "Coolify's proxy passes the visitors on to this application. The copy in Coolify is stopped and kept, so you can go back at any time."
              : "The switch sends the visitors here without an interruption, and goes back by itself when the site does not work from here. Coolify's copy is stopped at the end, not removed."}
          </p>
          {data.blockers.map((b) => (
            <p key={b} className="text-xs text-danger">
              {b}
            </p>
          ))}
          {data.warnings.map((w) => (
            <p key={w} className="text-xs text-warning">
              {w}
            </p>
          ))}
          {data.data && data.blockers.length === 0 && (
            <label className="flex items-start gap-2 text-xs">
              <Checkbox checked={leaveData} onCheckedChange={(v) => setLeaveData(v === true)} aria-label="Switch without this data" />
              <span>
                <span className="block text-warning">{data.data}</span>
                <span className="text-muted-foreground">Switch without this data: the application here starts with what it has.</span>
              </span>
            </label>
          )}
          {data.former.length > 0 && (
            <ul className="grid gap-0.5 font-mono text-2xs text-muted-foreground" aria-label="Containers in Coolify">
              {data.former.map((c) => (
                <li key={c.name} className="break-all">
                  {c.name} · {c.running ? "running" : "stopped"}
                  {c.routed ? " · has visitors" : ""}
                </li>
              ))}
            </ul>
          )}
          <FormError message={error} />
          <div className="flex flex-wrap gap-2">
            {data.state !== "aethera" && (
              <Button
                disabled={busy || !data.canSwitch || (!!data.data && !leaveData)}
                onClick={() => void start("Switch to Aethera", () => api.handover.switch(id, leaveData))}
              >
                Switch to Aethera
              </Button>
            )}
            {data.state !== "coolify" && (
              <Button variant="outline" disabled={busy} onClick={() => void start("Back to Coolify", () => api.handover.revert(id))}>
                Back to Coolify
              </Button>
            )}
          </div>
          {job && (
            <JobProgress
              key={job.id}
              jobId={job.id}
              label={job.label}
              api={servers}
              onFinished={() => {
                setJob((j) => (j ? { ...j, running: false } : j));
                void status.refresh();
              }}
            />
          )}
        </>
      )}
    </section>
  );
}
