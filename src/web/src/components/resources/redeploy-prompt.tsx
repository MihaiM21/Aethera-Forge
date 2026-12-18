"use client";

import * as React from "react";
import { RedeployDialog } from "@/components/resources/redeploy-dialog";
import { resourcesApi, type ResourcesApi } from "@/lib/resources/api";

/** Tells the page that something was saved which only reaches the container when it is created again. `what` reads "Ports saved". */
type Ask = (what: string) => void;

const PromptContext = React.createContext<Ask>(() => {});

/**
 * Call it after a save that only takes effect on the next deployment. The page's {@link RedeployPromptProvider} then offers to redeploy; outside
 * a provider (or for a workload that never ran) it does nothing.
 */
export function useRedeployPrompt(): Ask {
  return React.useContext(PromptContext);
}

/**
 * For a form that saves several fields: the prompt goes up only when what a save sends differs from the last save (or from what the form started
 * with), so saving again without a change does not ask again. `signature` is any string that changes when the saved values do; call the returned
 * function once the save succeeded.
 */
export function useRedeployAfterSave(signature: string, what: string): () => void {
  const ask = useRedeployPrompt();
  const saved = React.useRef(signature);
  return React.useCallback(() => {
    if (signature === saved.current) return;
    saved.current = signature;
    ask(what);
  }, [ask, signature, what]);
}

const SERVICE_NOTE = "A redeploy recreates the container, so open connections are dropped; the data in its volumes is kept.";

/**
 * One "Redeploy to apply" dialog for a whole application or service page. Saving changes the configuration, but the running container keeps the
 * old one until the next deployment, which nothing on the page said. The tabs call {@link useRedeployPrompt}; this owns the dialog and starts the
 * deployment. A workload that has not been deployed yet needs no prompt: its first deploy applies everything.
 */
export function RedeployPromptProvider({
  kind,
  id,
  deployed,
  api = resourcesApi,
  children,
}: {
  kind: "applications" | "services";
  id: string;
  /** Whether it has run before (it has a current deployment). */
  deployed: boolean;
  api?: ResourcesApi;
  children: React.ReactNode;
}) {
  const [open, setOpen] = React.useState(false);
  const [what, setWhat] = React.useState("");
  const ask = React.useCallback<Ask>(
    (text) => {
      if (!deployed) return;
      setWhat(text);
      setOpen(true);
    },
    [deployed],
  );
  return (
    <PromptContext.Provider value={ask}>
      {children}
      <RedeployDialog
        open={open}
        onOpenChange={setOpen}
        what={what}
        note={kind === "services" ? SERVICE_NOTE : undefined}
        start={() => (kind === "services" ? api.services.deploy(id) : api.applications.redeploy(id))}
      />
    </PromptContext.Provider>
  );
}
