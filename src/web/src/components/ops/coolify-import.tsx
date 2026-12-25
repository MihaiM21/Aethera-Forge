"use client";

import * as React from "react";
import { FormError, SaveButton, fieldError, useAction } from "@/components/resources/form";
import { NativeSelect, SectionTitle } from "@/components/servers/common";
import { DetailLink } from "@/components/shell/detail-link";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Field } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { resourcesApi, type ResourcesApi } from "@/lib/resources/api";
import type { CoolifyImportResult, CoolifyPreview } from "@/lib/resources/types";
import { serversApi, type ServersApi } from "@/lib/servers/api";

/** Moves applications over from Coolify: look first (nothing changes), then create the chosen ones. Nothing is deployed. */
export function CoolifyImportTab({ api = resourcesApi, servers = serversApi }: { api?: ResourcesApi; servers?: ServersApi }) {
  const [url, setUrl] = React.useState("");
  const [token, setToken] = React.useState("");
  const [preview, setPreview] = React.useState<CoolifyPreview | null>(null);
  const [chosen, setChosen] = React.useState<ReadonlySet<string>>(new Set());
  const [serverList, setServerList] = React.useState<{ id: string; name: string }[]>([]);
  const [credentials, setCredentials] = React.useState<{ id: string; name: string }[]>([]);
  const [serverId, setServerId] = React.useState("");
  const [credentialId, setCredentialId] = React.useState("");
  const [includeDomains, setIncludeDomains] = React.useState(false);
  const [results, setResults] = React.useState<CoolifyImportResult[] | null>(null);
  const look = useAction();
  const create = useAction();

  async function onPreview(e: React.FormEvent) {
    e.preventDefault();
    setResults(null);
    const found = await look.run(async () => {
      const [list, git, result] = await Promise.all([
        servers.list({ limit: 100, sort: "name" }),
        api.gitCredentials.list(),
        api.imports.previewCoolify({ url: url.trim(), token: token.trim() }),
      ]);
      setServerList(list.items);
      setCredentials(git.items);
      setServerId((current) => current || (list.items[0]?.id ?? ""));
      return result;
    });
    setPreview(found ?? null);
    setChosen(new Set((found?.applications ?? []).filter((a) => !a.unsupported).map((a) => a.sourceId)));
  }

  async function onImport(e: React.FormEvent) {
    e.preventDefault();
    const done = await create.run(() =>
      api.imports.fromCoolify({
        url: url.trim(),
        token: token.trim(),
        serverId,
        applicationIds: [...chosen],
        gitCredentialId: credentialId || undefined,
        includeDomains,
      }),
    );
    if (done) setResults(done.results);
  }

  function toggle(id: string, on: boolean) {
    setChosen((current) => {
      const next = new Set(current);
      if (on) next.add(id);
      else next.delete(id);
      return next;
    });
  }

  const others = preview ? [...preview.services, ...preview.databases] : [];

  return (
    <div className="grid gap-6">
      <form className="grid max-w-xl gap-4" onSubmit={onPreview}>
        <SectionTitle>Import from Coolify</SectionTitle>
        <p className="text-sm text-muted-foreground">
          Reads your applications from Coolify&apos;s API. Nothing is deployed and nothing changes in Coolify. Create a token there with the read and
          read:sensitive permissions, and delete it when you are done.
        </p>
        <Field label="Coolify address" error={fieldError(look.fields, "url")} hint="For example https://coolify.example.com">
          {(c) => <Input {...c} className="font-mono" required value={url} onChange={(e) => setUrl(e.target.value)} />}
        </Field>
        {url.trim().toLowerCase().startsWith("http://") && (
          <p className="text-xs text-warning">Over http the token and your variables travel unencrypted: use this only on a private network.</p>
        )}
        <Field label="API token" error={fieldError(look.fields, "token")} hint="Used for this import only. It is not stored.">
          {(c) => <Input {...c} type="password" autoComplete="off" className="font-mono" required value={token} onChange={(e) => setToken(e.target.value)} />}
        </Field>
        <FormError message={look.error} />
        <div>
          <SaveButton pending={look.pending} disabled={!url.trim() || !token.trim()}>
            Look at Coolify
          </SaveButton>
        </div>
      </form>

      {preview && (
        <form className="grid gap-4" onSubmit={onImport}>
          <SectionTitle>{preview.applications.length} applications</SectionTitle>
          {preview.truncated && <p className="text-xs text-warning">Coolify holds more applications than one list shows. Import these, then look again.</p>}
          <ul className="grid gap-2">
            {preview.applications.map((a) => (
              <li key={a.sourceId} className="grid gap-1 border border-border p-3 text-sm">
                <label className="flex flex-wrap items-center gap-2">
                  <Checkbox checked={chosen.has(a.sourceId)} disabled={!!a.unsupported} onCheckedChange={(v) => toggle(a.sourceId, v === true)} aria-label={a.name} />
                  <span className="font-medium">{a.name}</span>
                  <Badge tone="outline">{a.sourceKind}</Badge>
                  <span className="text-muted-foreground">
                    {a.project} / {a.environment}
                  </span>
                </label>
                <p className="break-all font-mono text-xs text-muted-foreground">{a.repository ? `${a.repository} @ ${a.branch}` : a.image}</p>
                <p className="text-xs text-muted-foreground">
                  {a.variables} variables ({a.secrets} as secrets){a.domains.length > 0 && ` · ${a.domains.join(", ")}`}
                </p>
                {a.unsupported && <p className="text-xs text-danger">{a.unsupported}</p>}
                {a.hiddenVariables.length > 0 && <p className="text-xs text-warning">Set by hand (Coolify does not give them out): {a.hiddenVariables.join(", ")}</p>}
                {a.warnings.map((w) => (
                  <p key={w} className="text-xs text-warning">
                    {w}
                  </p>
                ))}
              </li>
            ))}
          </ul>

          {others.length > 0 && (
            <div className="grid gap-2">
              <SectionTitle>Recreate from a template</SectionTitle>
              <p className="text-xs text-muted-foreground">Services and databases are not imported. Create them from a template and restore their data.</p>
              <ul className="grid gap-1 font-mono text-xs">
                {others.map((o) => (
                  <li key={`${o.project}/${o.environment}/${o.name}`}>
                    {o.name} · {o.type} · {o.project} / {o.environment}
                  </li>
                ))}
              </ul>
            </div>
          )}

          <div className="grid max-w-xl gap-4">
            <Field label="Run on server" error={fieldError(create.fields, "serverId")}>
              {(c) => (
                <NativeSelect {...c} value={serverId} onChange={(e) => setServerId(e.target.value)}>
                  {serverList.map((s) => (
                    <option key={s.id} value={s.id}>
                      {s.name}
                    </option>
                  ))}
                </NativeSelect>
              )}
            </Field>
            <Field label="Git credential" hint="For private repositories on the credential's host.">
              {(c) => (
                <NativeSelect {...c} value={credentialId} onChange={(e) => setCredentialId(e.target.value)}>
                  <option value="">None</option>
                  {credentials.map((g) => (
                    <option key={g.id} value={g.id}>
                      {g.name}
                    </option>
                  ))}
                </NativeSelect>
              )}
            </Field>
            <label className="flex items-start gap-2 text-sm">
              <Checkbox checked={includeDomains} onCheckedChange={(v) => setIncludeDomains(v === true)} aria-label="Add the domains too" />
              <span>
                Add the domains too
                <span className="block text-xs text-muted-foreground">Leave off until DNS points at this server; otherwise certificates cannot be issued.</span>
              </span>
            </label>
            <FormError message={create.error} />
            <div>
              <Button type="submit" disabled={create.pending || chosen.size === 0 || !serverId}>
                Import {chosen.size} {chosen.size === 1 ? "application" : "applications"}
              </Button>
            </div>
          </div>
        </form>
      )}

      {results && (
        <div className="grid gap-2" role="status">
          <SectionTitle>Result</SectionTitle>
          <ul className="grid gap-2">
            {results.map((r) => (
              <li key={r.sourceId} className="grid gap-1 border border-border p-3 text-sm">
                <p className="flex flex-wrap items-center gap-2">
                  <Badge tone="outline">{r.status}</Badge>
                  {r.applicationId ? (
                    <DetailLink href={`/applications/${encodeURIComponent(r.applicationId)}`} className="focus-ring font-medium hover:text-lime">
                      {r.name}
                    </DetailLink>
                  ) : (
                    <span className="font-medium">{r.name}</span>
                  )}
                </p>
                {r.message && <p className={r.status === "failed" ? "text-xs text-danger" : "text-xs text-muted-foreground"}>{r.message}</p>}
                {r.warnings.map((w) => (
                  <p key={w} className="text-xs text-warning">
                    {w}
                  </p>
                ))}
              </li>
            ))}
          </ul>
          <p className="text-xs text-muted-foreground">Check each application, then deploy it. Automatic deploys are off until you turn them on.</p>
        </div>
      )}
    </div>
  );
}
