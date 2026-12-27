"use client";

import * as React from "react";
import { FormError, SaveButton, fieldError, numOrUndef, useAction } from "@/components/resources/form";
import { Field } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { serversApi, type ServersApi } from "@/lib/servers/api";
import type { Server } from "@/lib/servers/types";

/**
 * The host ports of the server's proxy (ADR 0017): 80 and 443, or others while another platform holds those. The API applies a change on
 * the server first and keeps the old ports when it does not work, so a refused change shows why and nothing else happens.
 */
export function ProxyPortsForm({ server, api = serversApi, onSaved }: { server: Server; api?: ServersApi; onSaved: () => void }) {
  const currentHttp = Number(server.proxyHttpPort ?? 80);
  const currentHttps = Number(server.proxyHttpsPort ?? 443);
  const [http, setHttp] = React.useState(String(currentHttp));
  const [https, setHttps] = React.useState(String(currentHttps));
  const act = useAction();
  const standard = currentHttp === 80 && currentHttps === 443;
  const changed = numOrUndef(http) !== currentHttp || numOrUndef(https) !== currentHttps;

  async function apply(httpPort: number | undefined, httpsPort: number | undefined) {
    if (await act.runOk(() => api.setProxyPorts(server.id, { httpPort: httpPort ?? null, httpsPort: httpsPort ?? null }), "Proxy ports changed")) onSaved();
  }

  return (
    <form
      className="grid max-w-2xl gap-4 border border-border bg-card p-5"
      noValidate
      onSubmit={(e) => {
        e.preventDefault();
        void apply(numOrUndef(http), numOrUndef(https));
      }}
    >
      {!standard && (
        <p role="note" className="border border-warning/60 px-3 py-2 text-xs text-muted-foreground">
          This proxy runs next to another one. Sites answer here with the port in the address, and Let&apos;s Encrypt certificates are only issued through a DNS provider
          until it is on port 80.
        </p>
      )}
      <div className="grid gap-4 sm:grid-cols-2">
        <Field label="HTTP port" error={fieldError(act.fields, "httpPort")}>
          {(c) => <Input {...c} inputMode="numeric" className="font-mono" value={http} onChange={(e) => setHttp(e.target.value)} autoComplete="off" />}
        </Field>
        <Field label="HTTPS port" error={fieldError(act.fields, "httpsPort")}>
          {(c) => <Input {...c} inputMode="numeric" className="font-mono" value={https} onChange={(e) => setHttps(e.target.value)} autoComplete="off" />}
        </Field>
      </div>
      <p className="text-xs text-muted-foreground">
        The proxy restarts on the new ports, which interrupts the sites on this server for a moment. A port that something else uses is refused and the proxy stays where
        it is.
      </p>
      <FormError message={act.error} />
      <div className="flex flex-wrap gap-2">
        <SaveButton pending={act.pending} disabled={!changed}>
          Move the proxy
        </SaveButton>
      </div>
    </form>
  );
}
