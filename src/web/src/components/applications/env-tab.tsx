"use client";

import * as React from "react";
import { EyeIcon, EyeOffIcon, KeyRoundIcon, PlusIcon, Trash2Icon, UploadIcon } from "lucide-react";
import { FormError, SaveButton, useAction } from "@/components/resources/form";
import { useRedeployPrompt } from "@/components/resources/redeploy-prompt";
import { CopyButton, ErrorPanel, SectionTitle } from "@/components/servers/common";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Field } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Skeleton } from "@/components/ui/skeleton";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { toast } from "@/components/ui/sonner";
import { Textarea } from "@/components/ui/textarea";
import { ApiError } from "@/lib/api";
import { resourcesApi, type ResourcesApi } from "@/lib/resources/api";
import type { EnvVar } from "@/lib/resources/types";
import { parseDotenv } from "@/lib/resources/wizard";
import { toNum } from "@/lib/servers/format";
import { usePolled } from "@/lib/servers/use-polled";

export type WorkloadKind = "applications" | "services";

function EnvDialog({
  open,
  onOpenChange,
  existing,
  previewable,
  onSave,
}: {
  open: boolean;
  onOpenChange: (o: boolean) => void;
  existing: EnvVar | null;
  /** Applications can mark a variable as preview-only (ADR 0012). */
  previewable: boolean;
  onSave: (v: { key: string; value: string; secret: boolean; build: boolean; runtime: boolean; preview: boolean }) => Promise<boolean>;
}) {
  const [key, setKey] = React.useState(existing?.key ?? "");
  const [value, setValue] = React.useState(existing?.isSecret ? "" : (existing?.value ?? ""));
  const [secret, setSecret] = React.useState(existing?.isSecret ?? false);
  const [build, setBuild] = React.useState(existing?.isBuildTime ?? true);
  const [runtime, setRuntime] = React.useState(existing?.isRuntime ?? true);
  const [preview, setPreview] = React.useState(existing?.isPreview ?? false);
  const [show, setShow] = React.useState(false);
  const act = useAction();
  return (
    <Dialog open={open} onOpenChange={(o) => !act.pending && onOpenChange(o)}>
      <DialogContent>
        <form
          className="grid gap-4"
          onSubmit={async (e) => {
            e.preventDefault();
            const ok = await act.run(() => onSave({ key: key.trim(), value, secret, build, runtime, preview }));
            if (ok) onOpenChange(false);
          }}
        >
          <DialogHeader>
            <DialogTitle>{existing ? `Edit ${existing.key}` : "Add variable"}</DialogTitle>
            <DialogDescription>
              {existing?.isSecret ? "Leave the value empty to keep the current secret value." : "Variables are applied on the next deployment."}
            </DialogDescription>
          </DialogHeader>
          <Field label="Name">{(c) => <Input {...c} className="font-mono" value={key} disabled={Boolean(existing)} onChange={(e) => setKey(e.target.value)} required />}</Field>
          <Field label="Value">
            {(c) => (
              <div className="flex gap-2">
                <Input {...c} className="font-mono" type={secret && !show ? "password" : "text"} autoComplete="off" value={value} onChange={(e) => setValue(e.target.value)} />
                {secret && (
                  <Button type="button" variant="outline" size="icon" aria-label={show ? "Hide value" : "Show value"} onClick={() => setShow((v) => !v)}>
                    {show ? <EyeOffIcon aria-hidden="true" /> : <EyeIcon aria-hidden="true" />}
                  </Button>
                )}
              </div>
            )}
          </Field>
          <div className="flex flex-wrap gap-4 text-sm">
            <label className="flex items-center gap-2">
              <input type="checkbox" checked={secret} disabled={existing?.isSecret ?? false} onChange={(e) => setSecret(e.target.checked)} /> Secret (encrypted, masked)
            </label>
            <label className="flex items-center gap-2">
              <input type="checkbox" checked={build} onChange={(e) => setBuild(e.target.checked)} /> Build time
            </label>
            <label className="flex items-center gap-2">
              <input type="checkbox" checked={runtime} onChange={(e) => setRuntime(e.target.checked)} /> Runtime
            </label>
            {previewable && (
              <label className="flex items-center gap-2" title="Only pull request previews get this variable; it replaces a regular variable with the same name there.">
                <input type="checkbox" checked={preview} onChange={(e) => setPreview(e.target.checked)} /> Preview only
              </label>
            )}
          </div>
          <FormError message={act.error} />
          <DialogFooter>
            <Button type="button" variant="outline" onClick={() => onOpenChange(false)} disabled={act.pending}>
              Cancel
            </Button>
            <SaveButton pending={act.pending} disabled={!key.trim()}>
              Save
            </SaveButton>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}

/** Names that usually hold a credential: preselected as secrets, the user decides. */
const SENSITIVE_NAME = /PASS|PWD|SECRET|TOKEN|PRIVATE|CREDENTIAL|DSN|DATABASE_URL|REDIS_URL|MONGO(DB)?_URI|CONNECTION|(^|_)KEY($|_)|APIKEY/i;

type ImportOptions = { overwrite: boolean; secretKeys: string[] };

function ImportDialog({ open, onOpenChange, onImport }: { open: boolean; onOpenChange: (o: boolean) => void; onImport: (text: string, options: ImportOptions) => Promise<boolean> }) {
  const [text, setText] = React.useState("");
  const [overwrite, setOverwrite] = React.useState(true);
  const [choices, setChoices] = React.useState<Record<string, boolean>>({});
  const act = useAction();
  const names = [...new Set(parseDotenv(text).map((v) => v.key))];
  const count = names.length;
  const isSecret = (name: string) => choices[name] ?? SENSITIVE_NAME.test(name);
  return (
    <Dialog open={open} onOpenChange={(o) => !act.pending && onOpenChange(o)}>
      <DialogContent>
        <form
          className="grid gap-4"
          onSubmit={async (e) => {
            e.preventDefault();
            if (await act.run(() => onImport(text, { overwrite, secretKeys: names.filter(isSecret) }))) {
              setText("");
              onOpenChange(false);
            }
          }}
        >
          <DialogHeader>
            <DialogTitle>Import a .env file</DialogTitle>
            <DialogDescription>Names marked as secret are stored encrypted and masked. Existing secrets are never replaced by an import.</DialogDescription>
          </DialogHeader>
          <Field label=".env contents" hint={`${count} variable${count === 1 ? "" : "s"} found`}>
            {(c) => <Textarea {...c} rows={8} className="font-mono text-xs" value={text} onChange={(e) => setText(e.target.value)} placeholder={"KEY=value\nOTHER=value"} />}
          </Field>
          {count > 0 && (
            <fieldset className="border border-border">
              <legend className="px-1 font-mono text-2xs uppercase text-muted-foreground">Store as secret</legend>
              <div className="grid max-h-40 gap-1.5 overflow-y-auto px-2 py-2 text-xs">
                {names.map((name) => (
                  <label key={name} className="flex min-w-0 items-center gap-2 font-mono">
                    <input type="checkbox" checked={isSecret(name)} onChange={(e) => setChoices((c) => ({ ...c, [name]: e.target.checked }))} />
                    <span className="truncate">{name}</span>
                  </label>
                ))}
              </div>
            </fieldset>
          )}
          <label className="flex items-center gap-2 text-sm">
            <input type="checkbox" checked={overwrite} onChange={(e) => setOverwrite(e.target.checked)} /> Replace the values of existing names
          </label>
          <FormError message={act.error} />
          <DialogFooter>
            <Button type="button" variant="outline" onClick={() => onOpenChange(false)}>
              Cancel
            </Button>
            <SaveButton pending={act.pending} disabled={count === 0}>
              Import
            </SaveButton>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}

function RevealDialog({ env, api, onClose }: { env: EnvVar; api: ResourcesApi; onClose: () => void }) {
  const [value, setValue] = React.useState<string | null>(null);
  const act = useAction();
  return (
    <Dialog open onOpenChange={(o) => !o && onClose()}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Reveal {env.key}</DialogTitle>
          <DialogDescription>Revealing a secret needs the administrator role and is recorded in the audit log.</DialogDescription>
        </DialogHeader>
        {value === null ? (
          <Button
            onClick={async () => {
              const r = await act.run(() => api.secrets.reveal(env.secretId!));
              if (r) setValue(r.value);
            }}
            disabled={act.pending}
          >
            <EyeIcon aria-hidden="true" /> Reveal the current value
          </Button>
        ) : (
          <div className="flex items-center gap-2">
            <code className="min-w-0 flex-1 break-all border border-border bg-muted px-2 py-1.5 font-mono text-xs">{value}</code>
            <CopyButton text={value} />
          </div>
        )}
        <FormError message={act.error} />
        <DialogFooter>
          <Button variant="outline" onClick={onClose}>
            Close
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}

type EnvForm = { key: string; value: string; secret: boolean; build: boolean; runtime: boolean; preview: boolean };

/** An edit that sends nothing new (same flags, same plain value, no new secret value) does not change what the container gets. */
function sameEnv(e: EnvVar, v: EnvForm, kind: WorkloadKind): boolean {
  return (
    e.isBuildTime === v.build &&
    e.isRuntime === v.runtime &&
    (kind !== "applications" || (e.isPreview ?? false) === v.preview) &&
    (e.isSecret ? v.value === "" : (e.value ?? "") === v.value)
  );
}

/** Environment variables of an application or service. Secret values are masked: the API never returns them. Changes reach the container on the next deployment. */
export function EnvTab({ kind, id, slug, api = resourcesApi }: { kind: WorkloadKind; id: string; slug: string; api?: ResourcesApi }) {
  const list = usePolled((signal) => api.envVars.list(kind, id, { signal }), `env:${id}`, { intervalMs: null });
  const [editing, setEditing] = React.useState<EnvVar | "new" | null>(null);
  const [importing, setImporting] = React.useState(false);
  const [revealing, setRevealing] = React.useState<EnvVar | null>(null);
  const act = useAction();
  const askRedeploy = useRedeployPrompt();

  /** A deleted variable leaves its secret behind: number the name instead of failing. */
  async function createSecret(v: EnvForm) {
    const base = `${slug}_${v.key}${v.preview ? "_preview" : ""}`;
    for (let i = 1; ; i++) {
      try {
        return await api.secrets.create({ name: i === 1 ? base : `${base}_${i}`, value: v.value, workloadId: id });
      } catch (e) {
        if (i >= 20 || !(e instanceof ApiError) || e.code !== "secret.already_exists") throw e;
      }
    }
  }

  async function save(v: EnvForm): Promise<boolean> {
    const edited = editing && editing !== "new" ? editing : null;
    if (editing && editing !== "new") {
      const body: Record<string, unknown> = { isBuildTime: v.build, isRuntime: v.runtime };
      if (kind === "applications") body.isPreview = v.preview;
      if (editing.isSecret) {
        if (v.value && editing.secretId) await api.secrets.rotate(editing.secretId, v.value);
      } else if (v.secret) body.secretId = (await createSecret(v)).id;
      else body.value = v.value;
      await api.envVars.update(kind, id, editing.id, body);
    } else if (v.secret) {
      const secret = await createSecret(v);
      await api.envVars.create(kind, id, { key: v.key, secretId: secret.id, isBuildTime: v.build, isRuntime: v.runtime, isPreview: v.preview || undefined });
    } else {
      await api.envVars.create(kind, id, { key: v.key, value: v.value, isBuildTime: v.build, isRuntime: v.runtime, isPreview: v.preview || undefined });
    }
    await list.refresh();
    if (!edited) askRedeploy("Variable added");
    else if (!sameEnv(edited, v, kind)) askRedeploy("Variable saved");
    return true;
  }

  const rows = list.data?.items ?? [];
  return (
    <div className="flex flex-col gap-4">
      <SectionTitle
        index="01"
        actions={
          <div className="flex gap-2">
            <Button size="sm" variant="outline" onClick={() => setImporting(true)}>
              <UploadIcon aria-hidden="true" /> Import .env
            </Button>
            <Button size="sm" onClick={() => setEditing("new")}>
              <PlusIcon aria-hidden="true" /> Add variable
            </Button>
          </div>
        }
      >
        Environment variables
      </SectionTitle>
      <p className="text-xs text-muted-foreground">
        Changes apply on the next deployment.
        {kind === "applications" && (
          <>
            {" "}
            A value may refer to a shared variable of the project or environment: <code className="font-mono">{"{{project.NAME}}"}</code>,{" "}
            <code className="font-mono">{"{{environment.NAME}}"}</code>.
          </>
        )}
      </p>
      <FormError message={act.error} />
      {list.error && !list.data && <ErrorPanel error={list.error} onRetry={() => void list.refresh()} title="Could not load variables" />}
      {list.loading && <Skeleton className="h-24 w-full" />}
      {list.data && rows.length === 0 && <p className="border border-dashed border-border px-4 py-6 text-center text-sm text-muted-foreground">No variables yet.</p>}
      {rows.length > 0 && (
        <div className="overflow-x-auto border border-border">
          <Table>
            <TableHeader>
              <TableRow>
                <TableHead>Name</TableHead>
                <TableHead>Value</TableHead>
                <TableHead>Scope</TableHead>
                <TableHead className="w-32 text-right">Actions</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {rows.map((v) => (
                <TableRow key={v.id}>
                  <TableCell className="font-mono text-xs">{v.key}</TableCell>
                  <TableCell className="max-w-72 truncate font-mono text-xs text-muted-foreground">
                    {v.isSecret ? (
                      <span className="inline-flex items-center gap-1.5">
                        <KeyRoundIcon className="size-3 text-lime" aria-hidden="true" /> ••••••••{v.secretVersion ? ` (v${toNum(v.secretVersion)})` : ""}
                      </span>
                    ) : (
                      v.value
                    )}
                  </TableCell>
                  <TableCell>
                    <span className="flex gap-1">
                      {v.isBuildTime && <Badge tone="outline">build</Badge>}
                      {v.isRuntime && <Badge tone="outline">runtime</Badge>}
                      {v.isPreview && <Badge tone="brand">preview</Badge>}
                    </span>
                  </TableCell>
                  <TableCell className="text-right">
                    {v.isSecret && v.secretId && (
                      <Button size="icon-sm" variant="ghost" aria-label={`Reveal ${v.key}`} onClick={() => setRevealing(v)}>
                        <EyeIcon aria-hidden="true" />
                      </Button>
                    )}
                    <Button size="sm" variant="ghost" onClick={() => setEditing(v)}>
                      Edit
                    </Button>
                    <Button
                      size="icon-sm"
                      variant="ghost"
                      aria-label={`Delete ${v.key}`}
                      onClick={async () => {
                        if (!window.confirm(`Delete ${v.key}?`)) return;
                        if (await act.runOk(() => api.envVars.remove(kind, id, v.id), `${v.key} deleted`)) {
                          await list.refresh();
                          askRedeploy("Variable deleted");
                        }
                      }}
                    >
                      <Trash2Icon aria-hidden="true" />
                    </Button>
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        </div>
      )}
      {editing && <EnvDialog key={editing === "new" ? "new" : editing.id} open onOpenChange={(o) => !o && setEditing(null)} existing={editing === "new" ? null : editing} previewable={kind === "applications"} onSave={save} />}
      {revealing && <RevealDialog env={revealing} api={api} onClose={() => setRevealing(null)} />}
      {importing && (
        <ImportDialog
          open
          onOpenChange={(o) => !o && setImporting(false)}
          onImport={async (text, options) => {
            const result = await api.envVars.importDotenv(kind, id, text, options);
            toast.success(`${result.created?.length ?? 0} added, ${result.updated?.length ?? 0} updated, ${result.skipped?.length ?? 0} skipped`);
            await list.refresh();
            askRedeploy("Variables imported");
            return true;
          }}
        />
      )}
    </div>
  );
}
