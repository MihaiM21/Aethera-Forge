"use client";

import * as React from "react";
import Link from "next/link";
import { FormError } from "@/components/resources/form";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { serversApi, type ServersApi } from "@/lib/servers/api";
import { errorMessage } from "@/lib/servers/errors";
import type { PortTakeover, PreparedTakeover, Server } from "@/lib/servers/types";
import { usePolled } from "@/lib/servers/use-polled";
import { JobProgress } from "./job-progress";

type Site = PortTakeover["sites"][number];

const READINESS: Record<Site["readiness"], { tone: "success" | "warning" | "danger"; label: string }> = {
  ready: { tone: "success", label: "ready" },
  prepare: { tone: "warning", label: "address missing" },
  coolify: { tone: "danger", label: "would stop" },
};

const day = new Intl.DateTimeFormat("en-GB", { day: "numeric", month: "short", year: "numeric" });

/**
 * Takes ports 80 and 443 over from Coolify's proxy, with its certificates and without refusing a visitor, and gives them back (ADR 0021). Shown only
 * on a server that has a proxy of Coolify. The API decides what is ready and why not.
 */
export function PortTakeoverPanel({ server, api = serversApi, onChanged }: { server: Server; api?: ServersApi; onChanged: () => void }) {
  const status = usePolled((signal) => api.takeover.get(server.id, { signal }), `takeover-${server.id}`, { intervalMs: 30_000 });
  const [leaveSites, setLeaveSites] = React.useState(false);
  const [pending, setPending] = React.useState(false);
  const [error, setError] = React.useState<string | null>(null);
  const [prepared, setPrepared] = React.useState<PreparedTakeover | null>(null);
  const [job, setJob] = React.useState<{ id: string; label: string; running: boolean } | null>(null);
  const data = status.data;
  // Without Coolify there is nothing to take over; a server that cannot be reached says so elsewhere on this page.
  if (!data || data.holder === "none") return null;

  const busy = pending || !!job?.running;
  const missing = data.sites.filter((s) => s.readiness === "prepare");
  const lost = data.sites.filter((s) => s.readiness === "coolify");

  async function run(action: () => Promise<void>) {
    setPending(true);
    setError(null);
    try {
      await action();
    } catch (e) {
      setError(errorMessage(e));
    } finally {
      setPending(false);
      await status.refresh();
    }
  }

  return (
    <section aria-labelledby="takeover-title" className="grid max-w-2xl gap-3 border border-border bg-card p-5">
      <p className="flex flex-wrap items-center gap-2 text-sm">
        <span id="takeover-title">Ports 80 and 443</span>
        <Badge tone={data.holder === "aethera" ? "success" : "warning"}>{data.holder === "aethera" ? "Aethera" : "Coolify"}</Badge>
      </p>
      <p className="text-xs text-muted-foreground">
        {data.holder === "aethera"
          ? "Aethera's proxy took the ports and the certificates over from Coolify's, which is stopped and kept. Stop it in Coolify too (Server > Proxy), so that Coolify does not try to start it."
          : "Aethera's proxy takes the ports over with Coolify's certificates. Every site is tried on it first, new visitors are sent there while Coolify's proxy finishes its requests, and nobody is refused. If a site does not work, nothing changes."}
      </p>
      {data.holder === "coolify" && (
        <>
          <ul className="grid gap-1.5" aria-label="Sites of Coolify's proxy">
            {data.sites.map((s) => (
              <li key={s.host + s.path} className="grid gap-0.5 text-xs">
                <span className="flex flex-wrap items-center gap-2">
                  <Badge tone={READINESS[s.readiness].tone}>{READINESS[s.readiness].label}</Badge>
                  <span className="break-all font-mono">
                    {s.https ? "https" : "http"}://{s.host}
                    {s.path === "/" ? "" : s.path}
                  </span>
                  {s.workloadId && (
                    <Link href={`/${s.workloadKind === "service" ? "services" : "applications"}/${s.workloadId}`} className="underline underline-offset-2">
                      {s.workloadName}
                    </Link>
                  )}
                  {typeof s.certificateUntil === "string" && <span className="text-muted-foreground">certificate until {day.format(new Date(s.certificateUntil))}</span>}
                </span>
                {s.reason && <span className="text-muted-foreground">{s.reason}</span>}
              </li>
            ))}
            {data.sites.length === 0 && <li className="text-xs text-muted-foreground">Coolify&apos;s proxy serves no site of a container.</li>}
          </ul>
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
          {missing.length > 0 && (
            <div className="grid gap-2 text-xs text-muted-foreground">
              <p>
                {missing.length === 1 ? "One address is" : `${missing.length} addresses are`} not in Aethera yet. Preparing adds {missing.length === 1 ? "it" : "them"} and
                deploys the same version of the application again. Visitors still come in through Coolify&apos;s proxy meanwhile.
              </p>
              <div>
                <Button variant="outline" disabled={busy} onClick={() => void run(async () => setPrepared(await api.takeover.prepare(server.id)))}>
                  Prepare the sites
                </Button>
              </div>
            </div>
          )}
          {prepared && (
            <div role="status" className="grid gap-0.5 text-xs text-muted-foreground">
              {prepared.deployments.map((d) => (
                <Link key={d.deploymentId} href={`/deployments/${d.deploymentId}`} className="underline underline-offset-2">
                  {d.name} is being deployed
                </Link>
              ))}
              {prepared.problems.map((p) => (
                <span key={p} className="text-danger">
                  {p}
                </span>
              ))}
            </div>
          )}
          {lost.length > 0 && missing.length === 0 && data.blockers.length === 0 && (
            <label className="flex items-start gap-2 text-xs">
              <Checkbox checked={leaveSites} onCheckedChange={(v) => setLeaveSites(v === true)} aria-label="Let these sites stop working" />
              <span>
                Let {lost.length === 1 ? "this site" : "these sites"} stop working:{" "}
                <span className="break-all font-mono text-muted-foreground">{lost.map((s) => s.host + (s.path === "/" ? "" : s.path)).join(", ")}</span>
              </span>
            </label>
          )}
        </>
      )}
      <FormError message={error} />
      <div className="flex flex-wrap gap-2">
        {data.holder === "coolify" ? (
          <Button
            disabled={busy || data.blockers.length > 0 || missing.length > 0 || (lost.length > 0 && !leaveSites)}
            onClick={() => void run(async () => setJob({ id: (await api.takeover.start(server.id, leaveSites)).id, label: "Take over ports 80 and 443", running: true }))}
          >
            Take over ports 80 and 443
          </Button>
        ) : (
          <Button
            variant="outline"
            disabled={busy}
            onClick={() => void run(async () => setJob({ id: (await api.takeover.revert(server.id)).id, label: "Give the ports back to Coolify", running: true }))}
          >
            Give the ports back to Coolify
          </Button>
        )}
      </div>
      {job && (
        <JobProgress
          key={job.id}
          jobId={job.id}
          label={job.label}
          api={api}
          onFinished={() => {
            setJob((j) => (j ? { ...j, running: false } : j));
            void status.refresh();
            onChanged();
          }}
        />
      )}
    </section>
  );
}
