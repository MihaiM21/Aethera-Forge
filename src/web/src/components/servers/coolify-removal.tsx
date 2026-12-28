"use client";

import * as React from "react";
import Link from "next/link";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { ConfirmDialog } from "@/components/ui/confirm-dialog";
import { serversApi, type ServersApi } from "@/lib/servers/api";
import { formatBytes, toNum } from "@/lib/servers/format";
import type { CoolifyRemoval, Server } from "@/lib/servers/types";
import { usePolled } from "@/lib/servers/use-polled";
import { SectionTitle } from "./common";
import { JobProgress } from "./job-progress";

type Step = "containers" | "volumes" | "archives";

const STATE: Record<CoolifyRemoval["resources"][number]["state"], { tone: "success" | "neutral" | "danger" | "warning"; label: string }> = {
  moved: { tone: "success", label: "in Aethera" },
  idle: { tone: "neutral", label: "stopped" },
  active: { tone: "danger", label: "in use" },
  unmoved: { tone: "warning", label: "data not in Aethera" },
};

const plural = (n: number, one: string, many = `${one}s`) => `${n} ${n === 1 ? one : many}`;

/** The set with the name in it, or without it. */
function toggled(set: ReadonlySet<string>, name: string, on: boolean): Set<string> {
  const next = new Set(set);
  if (on) next.add(name);
  else next.delete(name);
  return next;
}

/**
 * Takes Coolify off the server in three steps, each with its own confirmation: containers, volumes, archives (ADR 0022). The API decides what belongs
 * to Coolify and what would be lost; whatever would be has to be ticked here by itself.
 */
export function CoolifyRemovalPanel({ server, api = serversApi }: { server: Server; api?: ServersApi }) {
  const status = usePolled((signal) => api.coolify.get(server.id, { signal }), `coolify-${server.id}`, { intervalMs: 60_000 });
  const [discard, setDiscard] = React.useState<ReadonlySet<string>>(new Set());
  // What was ticked by hand. Until then only volumes that have a copy in Aethera are chosen: the only copy of something is never the default.
  const [picked, setPicked] = React.useState<Readonly<Record<string, boolean>>>({});
  const [step, setStep] = React.useState<Step | null>(null);
  const [job, setJob] = React.useState<{ id: string; label: string; running: boolean } | null>(null);
  const data = status.data;
  // Shown while there is something of Coolify, and until the last job was read.
  if (!data || (data.presence === "none" && !job)) return null;

  const busy = !!job?.running;
  const lost = data.resources.filter((r) => r.needsConsent);
  const agreed = lost.every((r) => discard.has(r.id));
  const isChosen = (v: CoolifyRemoval["volumes"][number]) => picked[v.name] ?? v.copied;
  const chosen = data.volumes.filter(isChosen);
  const uncopied = chosen.filter((v) => !v.copied);

  async function confirm(name: string) {
    const [label, started] =
      step === "containers"
        ? ["Remove Coolify", await api.coolify.remove(server.id, name, lost.filter((r) => discard.has(r.id)).map((r) => r.id))]
        : step === "volumes"
          ? ["Delete Coolify's volumes", await api.coolify.removeVolumes(server.id, name, chosen.map((v) => v.name))]
          : ["Delete the archives", await api.coolify.removeArchives(server.id, name)];
    setJob({ id: (started as { id: string }).id, label: label as string, running: true });
  }

  return (
    <section aria-labelledby="coolify-title" className="grid gap-4">
      <SectionTitle>
        <span id="coolify-title">Remove Coolify</span>
      </SectionTitle>
      <div className="grid max-w-2xl gap-3 border border-border bg-card p-5 text-xs">
        {data.presence === "installed" && (
          <>
            <p className="text-muted-foreground">
              Removes Coolify, the containers of its applications and databases, and Aethera&apos;s bridges to them. After that nothing can go back to Coolify. No volume,
              folder or image is deleted: that comes afterwards, if you want it.
            </p>
            <ul className="grid gap-1.5" aria-label="What Coolify runs">
              {data.resources.map((r) => (
                <li key={r.id} className="grid gap-0.5">
                  <span className="flex flex-wrap items-center gap-2">
                    <Badge tone={STATE[r.state].tone}>{STATE[r.state].label}</Badge>
                    {r.workloadId ? (
                      <Link href={`/${r.workloadKind === "service" ? "services" : "applications"}/${r.workloadId}`} className="underline underline-offset-2">
                        {r.name}
                      </Link>
                    ) : (
                      <span>{r.name}</span>
                    )}
                    <span className="text-muted-foreground">{plural(r.containers.length, "container")}</span>
                  </span>
                  {r.needsConsent && (
                    <label className="flex items-start gap-2 text-muted-foreground">
                      <Checkbox
                        checked={discard.has(r.id)}
                        onCheckedChange={(v) => setDiscard((s) => toggled(s, r.id, v === true))}
                        aria-label={`Remove ${r.name} anyway`}
                        disabled={busy}
                      />
                      <span>
                        {r.reason} <span className="text-foreground">Remove it anyway.</span>
                      </span>
                    </label>
                  )}
                </li>
              ))}
              {data.platform.length > 0 && <li className="break-all font-mono text-2xs text-muted-foreground">Coolify itself: {data.platform.join(", ")}</li>}
            </ul>
            {data.blockers.map((b) => (
              <p key={b} className="text-danger">
                {b}
              </p>
            ))}
            <div>
              <Button variant="destructive" disabled={busy || data.blockers.length > 0 || !agreed} onClick={() => setStep("containers")}>
                Remove Coolify
              </Button>
            </div>
          </>
        )}
        {data.presence === "leftovers" && data.volumes.length > 0 && (
          <>
            <p className="text-muted-foreground">Coolify is gone. Its volumes are still on the server. Wait with this until everything has worked for a while.</p>
            <ul className="grid gap-1.5" aria-label="Volumes of Coolify">
              {data.volumes.map((v) => (
                <li key={v.name}>
                  <label className="flex items-start gap-2">
                    <Checkbox checked={isChosen(v)} onCheckedChange={(c) => setPicked((s) => ({ ...s, [v.name]: c === true }))} aria-label={`Delete ${v.name}`} disabled={busy} />
                    <span className="grid gap-0.5">
                      <span className="break-all font-mono">{v.name}</span>
                      <span className="text-muted-foreground">
                        {v.owner} · {v.sizeBytes == null ? "size unknown" : formatBytes(v.sizeBytes)} ·{" "}
                        {v.copied ? "copied to Aethera and archived" : "only here, archived before it is deleted"}
                      </span>
                    </span>
                  </label>
                </li>
              ))}
            </ul>
            <div>
              <Button variant="destructive" disabled={busy || chosen.length === 0} onClick={() => setStep("volumes")}>
                Delete {plural(chosen.length, "volume")}
              </Button>
            </div>
          </>
        )}
        {data.presence === "leftovers" && data.volumes.length === 0 && (
          <>
            <p className="text-muted-foreground">
              Coolify and its volumes are gone. {plural(toNum(data.archives) ?? 0, "encrypted archive")} ({formatBytes(data.archivesBytes)}) {toNum(data.archives) === 1 ? "is" : "are"} left in{" "}
              <span className="font-mono">{data.archivesPath}</span>: the last copy of what was in Coolify.
            </p>
            <div>
              <Button variant="destructive" disabled={busy} onClick={() => setStep("archives")}>
                Delete the archives
              </Button>
            </div>
          </>
        )}
        {data.warnings.map((w) => (
          <p key={w} className="text-warning">
            {w}
          </p>
        ))}
        {data.folders.length > 0 && (
          <p className="text-muted-foreground">
            Folders on the server that Aethera does not touch: <span className="break-all font-mono">{data.folders.join(", ")}</span>
          </p>
        )}
        {job && (
          <JobProgress
            key={job.id}
            jobId={job.id}
            label={job.label}
            api={api}
            onFinished={() => {
              setJob((j) => (j ? { ...j, running: false } : j));
              void status.refresh();
            }}
          />
        )}
      </div>
      <ConfirmDialog
        open={step !== null}
        onOpenChange={(open) => !open && setStep(null)}
        resourceName={server.name}
        title={step === "volumes" ? "Delete Coolify's volumes" : step === "archives" ? "Delete the archives" : "Remove Coolify"}
        confirmLabel={step === "containers" ? "Remove" : "Delete"}
        description={
          step === "volumes"
            ? `${plural(chosen.length, "volume")} will be deleted. This cannot be undone.${uncopied.length > 0 ? ` ${plural(uncopied.length, "of them was", "of them were")} never copied to Aethera: an encrypted archive is made first.` : ""}`
            : step === "archives"
              ? "The last copy of what was in Coolify will be deleted. This cannot be undone."
              : `Coolify and all its containers will be removed, and nothing can go back to it. The volumes stay.${lost.length > 0 ? ` This also removes ${lost.map((r) => r.name).join(", ")}.` : ""}`
        }
        onConfirm={confirm}
      />
    </section>
  );
}
