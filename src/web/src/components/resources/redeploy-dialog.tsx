"use client";

import * as React from "react";
import { Loader2Icon, RocketIcon } from "lucide-react";
import { FormError } from "@/components/resources/form";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { errorMessage } from "@/lib/servers/errors";
import { navigateTo } from "@/lib/navigate";

/**
 * Shown after a setting that only reaches the container when it is created again (published ports, ...) was saved. Saving changes the
 * configuration; the running container keeps the old one until the next deployment, which nothing else on the page says. Offers to start
 * that deployment now (and goes to it) or later.
 */
export function RedeployDialog({
  open,
  onOpenChange,
  what,
  note,
  start,
}: {
  open: boolean;
  onOpenChange: (open: boolean) => void;
  /** What happened, as the start of the sentence: "Ports saved", "Variable removed". */
  what: string;
  /** More on what a redeploy does here. */
  note?: React.ReactNode;
  /** Queues the deployment. */
  start: () => Promise<{ id: string }>;
}) {
  const [pending, setPending] = React.useState(false);
  const [error, setError] = React.useState<string | null>(null);

  function handleOpenChange(next: boolean) {
    if (pending) return; // do not dismiss mid-request
    if (!next) setError(null);
    onOpenChange(next);
  }

  async function redeploy() {
    setPending(true);
    setError(null);
    try {
      const deployment = await start();
      navigateTo(`/deployments/${encodeURIComponent(deployment.id)}`);
    } catch (e) {
      setError(errorMessage(e));
      setPending(false);
    }
  }

  return (
    <Dialog open={open} onOpenChange={handleOpenChange}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle className="flex items-center gap-2">
            <RocketIcon className="size-5 text-lime" aria-hidden="true" />
            Redeploy to apply
          </DialogTitle>
          <DialogDescription>
            {what}, but not active yet: the running container keeps the old settings until it is created again, which happens on the next deployment.
          </DialogDescription>
        </DialogHeader>
        {note && <p className="text-xs text-muted-foreground">{note}</p>}
        <FormError message={error} />
        <DialogFooter>
          <Button type="button" variant="outline" onClick={() => handleOpenChange(false)} disabled={pending}>
            Later
          </Button>
          <Button type="button" onClick={() => void redeploy()} disabled={pending}>
            {pending ? <Loader2Icon className="animate-spin" aria-hidden="true" /> : <RocketIcon aria-hidden="true" />}
            Redeploy now
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
