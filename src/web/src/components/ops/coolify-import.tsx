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

/** One resource of Coolify: what it becomes, and whether it can be chosen. The three kinds are shown alike. */
type Item = {
  sourceId: string;
  name: string;
  badge: string;
  where: string;
  detail: string | null | undefined;
  facts: string[];
  hidden: string[];
  warnings: string[];
  unsupported: string | null | undefined;
  /** Link to what it was imported as earlier. */
  importedHref: string | null;
};

const count = (n: number | string, one: string, many = `${one}s`) => `${n} ${Number(n) === 1 ? one : many}`;
const facts = (...parts: Array<string | false | null | undefined>) => parts.filter((p): p is string => !!p);
const idHref = (kind: "applications" | "services", id: string | null | undefined) => (id ? `/${kind}/${encodeURIComponent(id)}` : null);

export function itemsOf(preview: CoolifyPreview): Record<"databases" | "services" | "applications", Item[]> {
  return {
    databases: preview.databases.map((d) => ({
      sourceId: d.sourceId,
      name: d.name,
      badge: d.templateKey ?? d.type,
      where: `${d.project} / ${d.environment}`,
      detail: d.image,
      facts: facts(d.volumes.length > 0 && `volume ${d.volumes.join(", ")}`, d.publicPort != null && `open to the internet on ${d.publicPort} in Coolify`),
      hidden: [],
      warnings: d.warnings,
      unsupported: d.unsupported,
      importedHref: idHref("services", d.importedId),
    })),
    services: preview.services.map((s) => ({
      sourceId: s.sourceId,
      name: s.name,
      badge: s.type,
      where: `${s.project} / ${s.environment}`,
      detail: s.images.join(", "),
      facts: facts(
        `${count(s.variables, "variable")} (${s.secrets} as secrets)`,
        s.volumes.length > 0 && count(s.volumes.length, "volume"),
        Number(s.scheduledTasks) > 0 && count(s.scheduledTasks, "scheduled task"),
        s.domains.join(", "),
      ),
      hidden: s.hiddenVariables,
      warnings: s.warnings,
      unsupported: s.unsupported,
      importedHref: idHref("applications", s.importedId),
    })),
    applications: preview.applications.map((a) => ({
      sourceId: a.sourceId,
      name: a.name,
      badge: a.sourceKind,
      where: `${a.project} / ${a.environment}`,
      detail: a.repository ? `${a.repository} @ ${a.branch}` : a.image,
      facts: facts(
        `${count(a.variables, "variable")} (${a.secrets} as secrets)`,
        a.volumes.length > 0 && count(a.volumes.length, "volume"),
        Number(a.scheduledTasks) > 0 && count(a.scheduledTasks, "scheduled task"),
        a.domains.join(", "),
      ),
      hidden: a.hiddenVariables,
      warnings: a.warnings,
      unsupported: a.unsupported,
      importedHref: idHref("applications", a.importedId),
    })),
  };
}

const selectable = (item: Item) => !item.unsupported && !item.importedHref;

function Group({ title, hint, items, chosen, onToggle }: { title: string; hint?: string; items: Item[]; chosen: ReadonlySet<string>; onToggle: (ids: string[], on: boolean) => void }) {
  if (items.length === 0) return null;
  const ids = items.filter(selectable).map((i) => i.sourceId);
  const all = ids.length > 0 && ids.every((id) => chosen.has(id));
  return (
    <section className="grid gap-2" aria-label={title}>
      <SectionTitle
        actions={
          ids.length > 1 && (
            <Button type="button" size="sm" variant="outline" onClick={() => onToggle(ids, !all)}>
              {all ? "Choose none" : "Choose all"}
            </Button>
          )
        }
      >
        {title} ({items.length})
      </SectionTitle>
      {hint && <p className="text-xs text-muted-foreground">{hint}</p>}
      <ul className="grid gap-2">
        {items.map((i) => (
          <li key={i.sourceId} className="grid gap-1 border border-border p-3 text-sm">
            <label className="flex flex-wrap items-center gap-2">
              <Checkbox checked={chosen.has(i.sourceId)} disabled={!selectable(i)} onCheckedChange={(v) => onToggle([i.sourceId], v === true)} aria-label={i.name} />
              <span className="font-medium">{i.name}</span>
              <Badge tone="outline">{i.badge}</Badge>
              <span className="text-muted-foreground">{i.where}</span>
            </label>
            {i.importedHref && (
              <p className="text-xs text-muted-foreground">
                <DetailLink href={i.importedHref} className="focus-ring underline underline-offset-2 hover:text-lime">
                  Already imported
                </DetailLink>
              </p>
            )}
            {i.detail && <p className="break-all font-mono text-xs text-muted-foreground">{i.detail}</p>}
            {i.facts.length > 0 && <p className="break-words text-xs text-muted-foreground">{i.facts.join(" · ")}</p>}
            {i.unsupported && <p className="text-xs text-danger">{i.unsupported}</p>}
            {!i.importedHref && i.hidden.length > 0 && <p className="text-xs text-warning">Set by hand (Coolify does not give them out): {i.hidden.join(", ")}</p>}
            {!i.importedHref &&
              i.warnings.map((w) => (
                <p key={w} className="text-xs text-warning">
                  {w}
                </p>
              ))}
          </li>
        ))}
      </ul>
    </section>
  );
}

/** Moves applications, services and databases over from Coolify: look first (nothing changes), then create the chosen ones. Nothing is deployed. */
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
  const [includePorts, setIncludePorts] = React.useState(false);
  const [results, setResults] = React.useState<CoolifyImportResult[] | null>(null);
  const items = React.useMemo(() => (preview ? itemsOf(preview) : null), [preview]);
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
    setChosen(new Set(found ? Object.values(itemsOf(found)).flat().filter(selectable).map((i) => i.sourceId) : []));
  }

  async function onImport(e: React.FormEvent) {
    e.preventDefault();
    if (!items) return;
    const pick = (list: Item[]) => list.filter((i) => chosen.has(i.sourceId)).map((i) => i.sourceId);
    const done = await create.run(() =>
      api.imports.fromCoolify({
        url: url.trim(),
        token: token.trim(),
        serverId,
        applicationIds: pick(items.applications),
        databaseIds: pick(items.databases),
        serviceIds: pick(items.services),
        gitCredentialId: credentialId || undefined,
        includeDomains,
        includePublishedPorts: includePorts,
      }),
    );
    if (done) setResults(done.results);
  }

  function toggle(ids: string[], on: boolean) {
    setChosen((current) => {
      const next = new Set(current);
      for (const id of ids) {
        if (on) next.add(id);
        else next.delete(id);
      }
      return next;
    });
  }

  return (
    <div className="grid gap-6">
      <form className="grid max-w-xl gap-4" onSubmit={onPreview}>
        <SectionTitle>Import from Coolify</SectionTitle>
        <p className="text-sm text-muted-foreground">
          Reads your applications, services and databases from Coolify&apos;s API. Nothing is deployed and nothing changes in Coolify. Create a token there with the read and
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

      {preview && items && (
        <form className="grid gap-6" onSubmit={onImport}>
          {preview.truncated && <p className="text-xs text-warning">Coolify holds more than one list shows. Import these, then look again.</p>}
          <Group title="Databases" hint="Same image, user and password. The volumes start empty: move the data before you deploy one." items={items.databases} chosen={chosen} onToggle={toggle} />
          <Group title="Services" hint="One-click services become compose applications." items={items.services} chosen={chosen} onToggle={toggle} />
          <Group title="Applications" items={items.applications} chosen={chosen} onToggle={toggle} />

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
            <label className="flex items-start gap-2 text-sm">
              <Checkbox checked={includePorts} onCheckedChange={(v) => setIncludePorts(v === true)} aria-label="Publish the same ports" />
              <span>
                Publish the same ports
                <span className="block text-xs text-muted-foreground">
                  Leave off when Coolify runs on this server: it holds them, and a deployment would fail. Databases are always imported closed.
                </span>
              </span>
            </label>
            <FormError message={create.error} />
            <div>
              <Button type="submit" disabled={create.pending || chosen.size === 0 || !serverId}>
                Import {chosen.size} {chosen.size === 1 ? "resource" : "resources"}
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
                  {(idHref("applications", r.applicationId) ?? idHref("services", r.serviceId)) ? (
                    <DetailLink
                      href={(idHref("applications", r.applicationId) ?? idHref("services", r.serviceId))!}
                      className="focus-ring font-medium hover:text-lime"
                    >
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
          <p className="text-xs text-muted-foreground">Check each one before you deploy it, and move the data of a database first. Automatic deploys and scheduled tasks are off until you turn them on.</p>
        </div>
      )}
    </div>
  );
}
