"use client";

import * as React from "react";
import { FormError, fieldError, useAction } from "@/components/resources/form";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Field } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import type { ResourcesApi } from "@/lib/resources/api";
import type { GitCredential, GitHubManifest } from "@/lib/resources/types";

/** GitHub takes a new app's manifest as a posted form field, so the browser leaves for github.com. */
export function postManifest({ url, manifest }: GitHubManifest) {
  const form = document.createElement("form");
  form.method = "post";
  form.action = url;
  const input = document.createElement("input");
  input.type = "hidden";
  input.name = "manifest";
  input.value = manifest;
  form.appendChild(input);
  document.body.appendChild(form);
  form.submit();
}

export function ConnectGitHubDialog({ api, onClose, submit = postManifest }: { api: ResourcesApi; onClose: () => void; submit?: (m: GitHubManifest) => void }) {
  const [organization, setOrganization] = React.useState("");
  const act = useAction();
  return (
    <Dialog open onOpenChange={(o) => !o && !act.pending && onClose()}>
      <DialogContent>
        <form
          className="grid gap-4"
          onSubmit={async (e) => {
            e.preventDefault();
            const manifest = await act.run(() => api.gitCredentials.startGitHubApp({ organization: organization.trim() || undefined }));
            if (manifest) submit(manifest);
          }}
        >
          <DialogHeader>
            <DialogTitle>Connect GitHub</DialogTitle>
            <DialogDescription>
              Creates a private GitHub App that can read your repositories, comment on pull requests and tell Aethera about pushes. You continue on github.com and come back here.
            </DialogDescription>
          </DialogHeader>
          <Field label="GitHub organization" hint="Leave empty to create it in your own account." error={fieldError(act.fields, "organization")}>
            {(c) => <Input {...c} className="font-mono" value={organization} onChange={(e) => setOrganization(e.target.value)} />}
          </Field>
          <FormError message={act.error} />
          <DialogFooter>
            <Button type="button" variant="outline" onClick={onClose} disabled={act.pending}>
              Cancel
            </Button>
            <Button type="submit" disabled={act.pending}>
              Continue on GitHub
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}

/** True when GitHub just sent the browser back here. */
export function isGitHubReturn(search: string) {
  const query = new URLSearchParams(search);
  return (query.has("code") && query.has("state")) || query.has("installation_id");
}

/** Finishes what GitHub sent the browser back for (the new app's code, or a fresh installation) and removes it from the address. */
export function useGitHubReturn(api: ResourcesApi, onDone: () => void) {
  const act = useAction();
  const started = React.useRef(false);
  React.useEffect(() => {
    if (started.current || !isGitHubReturn(window.location.search)) return;
    started.current = true; // the code works once
    const query = new URLSearchParams(window.location.search);
    window.history.replaceState(null, "", `${window.location.pathname}#git`);
    const code = query.get("code");
    const state = query.get("state");
    void act
      .runOk(
        async () => {
          if (code && state) await api.gitCredentials.completeGitHubApp({ code, state });
          else {
            const apps = (await api.gitCredentials.list()).items.filter((c) => c.gitHubApp);
            for (const app of apps) await api.gitCredentials.refreshInstallation(app.id);
          }
        },
        code ? "GitHub App connected. Now install it on your repositories." : "GitHub App installation updated",
      )
      .then(onDone);
  });
  return act.error;
}

/** The extra line of a GitHub App credential: where it is installed, or what is left to do. */
export function GitHubAppStatus({ credential, api, onChanged }: { credential: GitCredential; api: ResourcesApi; onChanged: () => void }) {
  const app = credential.gitHubApp;
  const act = useAction();
  if (!app) return null;
  return (
    <div className="flex flex-wrap items-center gap-2 text-xs">
      {app.installationId ? (
        <span className="text-muted-foreground">
          Installed on <span className="font-mono">{app.account}</span>
        </span>
      ) : (
        <span className="text-warning">Not installed yet</span>
      )}
      <a className="focus-ring font-mono underline hover:text-lime" href={app.installUrl} target="_blank" rel="noreferrer">
        {app.installationId ? "Choose repositories" : "Install on GitHub"}
      </a>
      <Button
        size="sm"
        variant="outline"
        disabled={act.pending}
        onClick={async () => {
          if (await act.runOk(() => api.gitCredentials.refreshInstallation(credential.id), "Installation checked")) onChanged();
        }}
      >
        Check installation
      </Button>
      <FormError message={act.error} />
    </div>
  );
}
