"use client";

import * as React from "react";
import { FormError, SaveButton, fieldError, useAction } from "@/components/resources/form";
import { SectionTitle } from "@/components/servers/common";
import { Field } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";
import { resourcesApi, type ResourcesApi } from "@/lib/resources/api";
import type { Application } from "@/lib/resources/types";

const lines = (value: string) => value.split("\n").map((l) => l.trim()).filter(Boolean);

/** The commands run around the switch to a new version, and the files whose change makes a git push deploy. */
export function DeploySettingsForm({ app, api = resourcesApi, onSaved }: { app: Application; api?: ResourcesApi; onSaved: () => void }) {
  const [pre, setPre] = React.useState(app.deploy.preDeployCommand ?? "");
  const [post, setPost] = React.useState(app.deploy.postDeployCommand ?? "");
  const [service, setService] = React.useState(app.deploy.service ?? "");
  const [watch, setWatch] = React.useState(app.deploy.watchPaths.join("\n"));
  const act = useAction();
  const compose = app.sourceKind === "compose";

  return (
    <form
      className="grid max-w-3xl gap-5"
      onSubmit={async (e) => {
        e.preventDefault();
        const ok = await act.runOk(
          () =>
            api.applications.update(app.id, {
              deploy: {
                preDeployCommand: pre.trim(),
                postDeployCommand: post.trim(),
                ...(compose ? { service: service.trim() } : {}),
                ...(app.gitSource ? { watchPaths: lines(watch) } : {}),
              },
            }),
          "Deployment settings saved",
        );
        if (ok) onSaved();
      }}
    >
      <SectionTitle index="01">Deployment commands</SectionTitle>
      <p className="text-xs text-muted-foreground">
        Run with <code className="font-mono">sh -c</code> inside the container, from the next deployment on. A command that fails stops the deployment. Pull request
        previews never run them.
      </p>
      <Field label="Before deployment" hint="In the version that is running now, for example a backup. Skipped on the first deployment." error={fieldError(act.fields, "preDeployCommand")}>
        {(c) => <Input {...c} className="font-mono" value={pre} onChange={(e) => setPre(e.target.value)} />}
      </Field>
      <Field label="After deployment" hint="In the new version once it is healthy, for example database migrations. On failure the previous version keeps serving." error={fieldError(act.fields, "postDeployCommand")}>
        {(c) => <Input {...c} className="font-mono" placeholder="npm run migrate" value={post} onChange={(e) => setPost(e.target.value)} />}
      </Field>
      {compose && (
        <Field label="Compose service" hint="Which service the commands run in. Needed when the project has more than one." error={fieldError(act.fields, "service")}>
          {(c) => <Input {...c} className="font-mono" value={service} onChange={(e) => setService(e.target.value)} />}
        </Field>
      )}
      {app.gitSource && (
        <Field
          label="Watch paths"
          hint="One pattern per line, such as apps/web/** or !docs/**. A push deploys only when a matching file changed. Empty = every push."
          error={fieldError(act.fields, "watchPaths")}
        >
          {(c) => <Textarea {...c} rows={4} className="font-mono" value={watch} onChange={(e) => setWatch(e.target.value)} />}
        </Field>
      )}
      <FormError message={act.error} />
      <div>
        <SaveButton pending={act.pending} />
      </div>
    </form>
  );
}
