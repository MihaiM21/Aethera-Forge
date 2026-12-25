"use client";

import * as React from "react";
import { Trash2Icon } from "lucide-react";
import { FormError, fieldError, useAction } from "@/components/resources/form";
import { CopyButton, ErrorPanel, SectionTitle } from "@/components/servers/common";
import { Button } from "@/components/ui/button";
import { Field } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Switch } from "@/components/ui/switch";
import { ApiError } from "@/lib/api/errors";
import { resourcesApi, type ResourcesApi } from "@/lib/resources/api";
import { usePolled } from "@/lib/servers/use-polled";

/** Names that usually hold a credential: preselected as secrets, the user decides. */
const SENSITIVE_NAME = /PASS|PWD|SECRET|TOKEN|PRIVATE|CREDENTIAL|DSN|DATABASE_URL|REDIS_URL|MONGO(DB)?_URI|CONNECTION|(^|_)KEY($|_)|APIKEY/i;

export type SharedScope = { kind: "projects" | "environments"; id: string; name: string; slug: string };

/** The variables of a project, or of one environment. Remounted (keyed) when the scope changes. */
export function SharedVariables({ scope, api = resourcesApi }: { scope: SharedScope; api?: ResourcesApi }) {
  const list = usePolled((signal) => api.sharedVariables.list(scope.kind, scope.id, { signal }), `shared-${scope.id}`, { intervalMs: null });
  const [key, setKey] = React.useState("");
  const [value, setValue] = React.useState("");
  const [choice, setChoice] = React.useState<boolean | null>(null);
  const act = useAction();
  const secret = choice ?? SENSITIVE_NAME.test(key);
  const prefix = scope.kind === "projects" ? "project" : "environment";

  /** A deleted variable leaves its secret behind: number the name instead of failing. */
  async function createSecret(name: string) {
    for (let i = 1; ; i++) {
      try {
        return await api.secrets.create({
          name: i === 1 ? name : `${name}_${i}`,
          value,
          ...(scope.kind === "projects" ? { projectId: scope.id } : { environmentId: scope.id }),
        });
      } catch (e) {
        if (i >= 20 || !(e instanceof ApiError) || e.code !== "secret.already_exists") throw e;
      }
    }
  }

  async function add(e: React.FormEvent) {
    e.preventDefault();
    const ok = await act.runOk(async () => {
      const body = secret ? { key: key.trim(), secretId: (await createSecret(`${scope.slug}_${key.trim()}`)).id } : { key: key.trim(), value };
      await api.sharedVariables.create(scope.kind, scope.id, body);
    }, "Variable added");
    if (ok) {
      setKey("");
      setValue("");
      setChoice(null);
      void list.refresh();
    }
  }

  async function remove(id: string) {
    if (await act.runOk(() => api.sharedVariables.remove(scope.kind, scope.id, id), "Variable deleted")) void list.refresh();
  }

  return (
    <section className="flex flex-col gap-3">
      <SectionTitle index="04">Shared variables · {scope.name}</SectionTitle>
      <p className="text-xs text-muted-foreground">
        An application gets one only when a variable of its own refers to it, for example <code className="font-mono">{`{{${prefix}.NAME}}`}</code>. Changes apply at
        the next deployment. Pick an environment above for its variables.
      </p>
      {list.error ? <ErrorPanel error={list.error} title="Could not load the variables" onRetry={() => void list.refresh()} /> : null}
      {list.data && list.data.items.length > 0 && (
        <ul className="border border-border bg-card">
          {list.data.items.map((v) => (
            <li key={v.id} className="flex flex-wrap items-center justify-between gap-3 border-b border-border px-4 py-2 last:border-b-0">
              <div className="min-w-0">
                <p className="truncate font-mono text-sm">{v.key}</p>
                <p className="truncate font-mono text-2xs text-muted-foreground">{v.value}</p>
              </div>
              <div className="flex gap-2">
                <CopyButton text={v.reference} label="Copy reference" />
                <Button size="sm" variant="outline" aria-label={`Delete ${v.key}`} disabled={act.pending} onClick={() => void remove(v.id)}>
                  <Trash2Icon aria-hidden="true" />
                </Button>
              </div>
            </li>
          ))}
        </ul>
      )}
      <form className="grid items-end gap-3 sm:grid-cols-[1fr_1fr_auto_auto]" onSubmit={add}>
        <Field label="Name" error={fieldError(act.fields, "key")}>{(c) => <Input {...c} className="font-mono" value={key} onChange={(e) => setKey(e.target.value)} />}</Field>
        <Field label="Value" error={fieldError(act.fields, "value")}>
          {(c) => <Input {...c} className="font-mono" type={secret ? "password" : "text"} autoComplete="off" value={value} onChange={(e) => setValue(e.target.value)} />}
        </Field>
        <label className="flex h-9 items-center gap-2 text-sm">
          <Switch checked={secret} onCheckedChange={setChoice} aria-label="Store as a secret" /> Secret
        </label>
        <Button type="submit" disabled={act.pending || !key.trim() || !value}>
          Add variable
        </Button>
      </form>
      <FormError message={act.error} />
    </section>
  );
}
