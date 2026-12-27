"use client";

import * as React from "react";
import { Loader2Icon } from "lucide-react";
import { FormError, SaveButton, fieldError, numOrUndef, useAction } from "@/components/resources/form";
import { CopyButton, ErrorPanel, Facts, SectionTitle } from "@/components/servers/common";
import { Field } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Skeleton } from "@/components/ui/skeleton";
import { resourcesApi, type ResourcesApi } from "@/lib/resources/api";
import { usePolled } from "@/lib/servers/use-polled";

/** Where this page is once the UI moved from `from` to `to`; null when it was not opened on that port (a domain, a tunnel): it stays. */
export function movedUrl(href: string, from: number | null, to: number): string | null {
  const url = new URL(href);
  const port = url.port ? Number(url.port) : url.protocol === "https:" ? 443 : 80;
  if (from === null || port !== from) return null;
  url.port = String(to);
  return url.toString();
}

/**
 * The host port of the UI (ADR 0017). The updater container checks the port, restarts the control plane on it and goes back when that
 * fails. A page opened on the old port loses its connection, so it links to the new address from the start.
 */
export function HttpPortSection({ api = resourcesApi, index, href }: { api?: ResourcesApi; index: string; href?: string }) {
  const [target, setTarget] = React.useState<{ from: number | null; to: number } | null>(null);
  const status = usePolled((signal) => api.system.httpPort({ signal }), "http-port", { intervalMs: target ? 2000 : 0 });
  const [port, setPort] = React.useState("");
  const act = useAction();
  const data = status.data;
  const current = data?.port == null ? null : Number(data.port);
  const wanted = numOrUndef(port);
  const failed = data?.state === "failed" && data.targetPort != null;
  const working = !!target && !failed && data?.state !== "done";
  const next = target && !failed ? movedUrl(href ?? window.location.href, target.from, target.to) : null;

  async function save(e: React.FormEvent) {
    e.preventDefault();
    if (wanted === undefined) return;
    if (await act.runOk(() => api.system.setHttpPort(wanted))) {
      setTarget({ from: current, to: wanted });
      await status.refresh();
    }
  }

  return (
    <section aria-labelledby="http-port-title" className="grid gap-3">
      <SectionTitle index={index}>
        <span id="http-port-title">Port of the UI</span>
      </SectionTitle>
      {status.error && !data && <ErrorPanel error={status.error} title="Could not load the port" onRetry={() => void status.refresh()} />}
      {!data && !status.error && <Skeleton className="h-24 w-full" />}
      {data && (
        <form onSubmit={save} className="grid max-w-2xl gap-4 border border-border bg-card p-5" noValidate>
          <Facts rows={[["Now on", <span key="p" className="font-mono">{current ?? "not known"}</span>]]} />
          {data.available ? (
            <>
              <Field
                label="New port"
                error={fieldError(act.fields, "port")}
                hint="The UI restarts, which takes a few seconds. Your sites are not affected. Open the port in the server's firewall first."
              >
                {(c) => <Input {...c} inputMode="numeric" className="w-40 font-mono" placeholder="8090" value={port} onChange={(e) => setPort(e.target.value)} autoComplete="off" />}
              </Field>
              <FormError message={act.error} />
              <div>
                <SaveButton pending={act.pending || working} disabled={wanted === undefined || wanted === current}>
                  Change port
                </SaveButton>
              </div>
            </>
          ) : (
            <div role="note" className="flex flex-col gap-2 border border-dashed border-border px-3 py-2 text-xs text-muted-foreground">
              <p>No updater that can change the port is running, so change it on the server itself:</p>
              <span className="flex items-center gap-2 font-mono text-foreground">
                sudo aethera port 8090 <CopyButton text="sudo aethera port 8090" label="Copy command" />
              </span>
            </div>
          )}
          {(target || failed) && (
            <div role="status" className="grid gap-1 border border-border px-3 py-2 text-xs">
              <p className="flex items-center gap-2">
                {working && <Loader2Icon className="size-3.5 animate-spin" aria-hidden="true" />}
                {data.message ?? "Waiting for the updater."}
              </p>
              {next && (
                <p className="text-muted-foreground">
                  This page stops answering on the old port. Continue at{" "}
                  <a className="font-mono text-foreground underline underline-offset-2" href={next}>
                    {next}
                  </a>
                </p>
              )}
            </div>
          )}
        </form>
      )}
    </section>
  );
}
