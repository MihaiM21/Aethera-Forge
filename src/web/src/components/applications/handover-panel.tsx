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
import type { Handover, WorkloadKind } from "@/lib/resources/types";
import { serversApi, type ServersApi } from "@/lib/servers/api";
import { errorMessage } from "@/lib/servers/errors";
import { formatBytes } from "@/lib/servers/format";
import { usePolled } from "@/lib/servers/use-polled";

const STATE: Record<Handover["state"], { tone: "warning" | "success" | "danger"; label: string }> = {
  coolify: { tone: "warning", label: "served by Coolify" },
  aethera: { tone: "success", label: "served by Aethera" },
  unfinished: { tone: "danger", label: "unfinished" },
};

/** What the switch does, in the state it is in. Moving data stops the old copy for as long as the copy takes; moving visitors stops nothing. */
function explanation(h: Handover, kind: WorkloadKind, copies: boolean): string {
  if (h.state === "aethera")
    return kind === "services"
      ? "It runs here on its own data, under the host name it had in Coolify. The copy in Coolify is stopped and kept. Going back starts that copy on the data it had: what was written here since the switch stays here."
      : "Coolify's proxy passes the visitors on to this application. The copy in Coolify is stopped and kept, so you can go back at any time.";
  if (kind === "services")
    return "The switch stops the copy in Coolify, archives its data, unpacks it here and starts this service on it, under the same host name. Applications that use it cannot reach it meanwhile. If it does not come up here, Coolify's copy is started again.";
  if (copies)
    return "The switch stops the copy in Coolify, archives its data, unpacks it here and starts the application on it. Visitors wait meanwhile instead of getting an error. If it does not work from here, Coolify's copy is started again.";
  return "The switch sends the visitors here without an interruption, and goes back by itself when the site does not work from here. Coolify's copy is stopped at the end, not removed.";
}

/**
 * Moves what was imported from Coolify here, and back: the visitors of an application (ADR 0019), a database or an application with its data
 * (ADR 0020). The API reads from the server what is possible and why not; this shows it and starts the job.
 */
export function HandoverPanel({
  id,
  kind = "applications",
  api = resourcesApi,
  servers = serversApi,
}: {
  id: string;
  kind?: WorkloadKind;
  api?: ResourcesApi;
  servers?: ServersApi;
}) {
  const [job, setJob] = React.useState<{ id: string; label: string; running: boolean } | null>(null);
  const status = usePolled((signal) => api.handover.get(kind, id, { signal }), `handover-${id}`, { intervalMs: 60_000 });
  const [leaveData, setLeaveData] = React.useState(false);
  const [copyData, setCopyData] = React.useState(true);
  const [publishPorts, setPublishPorts] = React.useState(true);
  const [pending, setPending] = React.useState(false);
  const [error, setError] = React.useState<string | null>(null);
  const data = status.data;
  const busy = pending || !!job?.running;
  const copies = kind === "services" || (!!data && data.volumes.length > 0 && copyData);
  const ready = !!data && data.state !== "aethera" && data.blockers.length === 0;

  // Nothing of it is left in Coolify (ADR 0022): there is nowhere to go back to and nothing to say.
  if (data && data.state === "aethera" && data.former.length === 0) return null;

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
            <Badge tone={STATE[data.state].tone}>{kind === "services" ? STATE[data.state].label.replace("served by", "runs in") : STATE[data.state].label}</Badge>
            {data.sites.map((s) => (
              <span key={s} className="break-all font-mono text-xs text-muted-foreground">
                {s}
              </span>
            ))}
          </p>
          <p className="text-xs text-muted-foreground">
            {explanation(data, kind, copies)}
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
          {ready && data.volumes.length > 0 && (
            <div className="grid gap-1.5 text-xs">
              <ul className="grid gap-0.5 font-mono text-2xs text-muted-foreground" aria-label="Data to copy">
                {data.volumes.map((v) => (
                  <li key={`${v.source}${v.path}`} className="break-all">
                    {v.service ? `${v.service}:` : ""}
                    {v.path} · {v.sizeBytes == null ? "size unknown" : formatBytes(v.sizeBytes)}
                  </li>
                ))}
              </ul>
              {kind === "applications" && (
                <label className="flex items-start gap-2">
                  <Checkbox checked={copyData} onCheckedChange={(v) => setCopyData(v === true)} aria-label="Copy its data" />
                  <span>
                    Copy its data <span className="text-muted-foreground">Without it the application here starts with what it has.</span>
                  </span>
                </label>
              )}
            </div>
          )}
          {ready && copies && data.ports.length > 0 && (
            <label className="flex items-start gap-2 text-xs">
              <Checkbox checked={publishPorts} onCheckedChange={(v) => setPublishPorts(v === true)} aria-label="Keep its ports open" />
              <span>
                Keep port {data.ports.join(", ")} of the server open{" "}
                <span className="text-muted-foreground">Coolify opens it now. What connects from outside, your computer for example, goes on working.</span>
              </span>
            </label>
          )}
          {ready && data.data && (
            <label className="flex items-start gap-2 text-xs">
              <Checkbox checked={leaveData} onCheckedChange={(v) => setLeaveData(v === true)} aria-label="Switch without this data" />
              <span>
                <span className="block text-warning">{data.data}</span>
                <span className="text-muted-foreground">Switch without this data: it stays on the server, where it is.</span>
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
          {data.state !== "coolify" && data.revertBlocker && <p className="text-xs text-muted-foreground">{data.revertBlocker}</p>}
          <FormError message={error} />
          <div className="flex flex-wrap gap-2">
            {data.state !== "aethera" && (
              <Button
                disabled={busy || !data.canSwitch || (!!data.data && !leaveData)}
                onClick={() => void start("Switch to Aethera", () => api.handover.switch(kind, id, { leaveData, copyData: copies, publishPorts }))}
              >
                Switch to Aethera
              </Button>
            )}
            {data.state !== "coolify" && (
              <Button variant="outline" disabled={busy || !!data.revertBlocker} onClick={() => void start("Back to Coolify", () => api.handover.revert(kind, id))}>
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
