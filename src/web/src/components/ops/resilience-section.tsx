"use client";

import * as React from "react";
import Link from "next/link";
import {
  AlertTriangleIcon,
  CheckCircle2Icon,
  ChevronDownIcon,
  ChevronRightIcon,
  DownloadIcon,
  Loader2Icon,
  PlayIcon,
  RefreshCwIcon,
  SendIcon,
  ShieldCheckIcon,
  StethoscopeIcon,
  Trash2Icon,
} from "lucide-react";
import { FormError, fieldError, useAction } from "@/components/resources/form";
import { CopyButton, ErrorPanel, SectionTitle } from "@/components/servers/common";
import { DetailLink } from "@/components/shell/detail-link";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Field } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Skeleton } from "@/components/ui/skeleton";
import { Switch } from "@/components/ui/switch";
import { resourcesApi, type ResourcesApi } from "@/lib/resources/api";
import type { DeadManSwitch, DeadManSwitchTest, DoctorResponse, PreflightCheck, ResilienceOverview } from "@/lib/resources/types";
import { formatAgo, formatBytes, formatDateTime, toDate, toNum } from "@/lib/servers/format";
import { usePolled } from "@/lib/servers/use-polled";

const RECOVER_COMMAND = "sudo aethera recover --kit aethera-recovery-kit.ark --from-s3";
const MIN_PASSPHRASE_LENGTH = 12;

export function checkTone(status: string): "success" | "warning" | "danger" | "neutral" {
  switch (status.toLowerCase()) {
    case "ok":
    case "succeeded":
      return "success";
    case "warn":
    case "warning":
    case "skipped":
      return "warning";
    case "fail":
    case "failed":
    case "error":
      return "danger";
    default:
      return "neutral";
  }
}

export function doctorStatusLabel(status: string): string {
  switch (status.toLowerCase()) {
    case "ok":
      return "[OK]";
    case "warn":
    case "warning":
      return "[WARN]";
    case "fail":
    case "error":
      return "[FAIL]";
    default:
      return `[${status.toUpperCase()}]`;
  }
}

export function PreflightList({ checks }: { checks: PreflightCheck[] }) {
  if (checks.length === 0) return null;
  return (
    <ul aria-label="Update pre-flight checks" className="border border-border bg-card">
      {checks.map((c) => (
        <li key={c.name} className="flex flex-wrap items-start gap-2.5 border-b border-border px-3 py-2 text-xs last:border-b-0">
          <Badge tone={checkTone(c.status)}>{c.status.toLowerCase()}</Badge>
          <div className="min-w-0 flex-1">
            <p className="font-medium text-foreground">{c.name}</p>
            <p className="text-muted-foreground">{c.message}</p>
          </div>
        </li>
      ))}
    </ul>
  );
}

function RecoveryKitDialog({ api, onClose }: { api: ResourcesApi; onClose: () => void }) {
  const [passphrase, setPassphrase] = React.useState("");
  const [repeat, setRepeat] = React.useState("");
  const [includeS3Credentials, setIncludeS3Credentials] = React.useState(false);
  const [localError, setLocalError] = React.useState<string | null>(null);
  const act = useAction();

  React.useEffect(() => {
    return () => {
      setPassphrase("");
      setRepeat("");
    };
  }, []);

  function close() {
    if (act.pending) return;
    setPassphrase("");
    setRepeat("");
    setLocalError(null);
    onClose();
  }

  async function submit(e: React.FormEvent) {
    e.preventDefault();
    setLocalError(null);
    if (passphrase.length < MIN_PASSPHRASE_LENGTH) {
      setLocalError(`Passphrase must be at least ${MIN_PASSPHRASE_LENGTH} characters.`);
      return;
    }
    if (passphrase !== repeat) {
      setLocalError("Passphrases do not match.");
      return;
    }
    const result = await act.run(
      () => api.system.exportRecoveryKit({ passphrase, includeS3Credentials }),
      "Recovery kit downloaded",
    );
    if (result) {
      const url = URL.createObjectURL(result.blob);
      const a = document.createElement("a");
      a.href = url;
      a.download = result.filename || "aethera-recovery-kit.ark";
      a.click();
      window.setTimeout(() => URL.revokeObjectURL(url), 1000);
      setPassphrase("");
      setRepeat("");
      onClose();
    }
  }

  return (
    <Dialog open onOpenChange={(o) => !o && close()}>
      <DialogContent>
        <form onSubmit={submit} className="grid gap-4" noValidate>
          <DialogHeader>
            <DialogTitle>Export encrypted recovery kit</DialogTitle>
            <DialogDescription>
              Creates an ARK1 archive containing the master keyring and bootstrap parameters, encrypted with your passphrase (PBKDF2-HMAC-SHA256 + AEB1).
              Store the file and passphrase separately.
            </DialogDescription>
          </DialogHeader>
          <Field label="Passphrase" hint={`At least ${MIN_PASSPHRASE_LENGTH} characters. Never stored or logged by Aethera.`} error={fieldError(act.fields, "passphrase")}>
            {(c) => (
              <Input
                {...c}
                type="password"
                autoComplete="new-password"
                value={passphrase}
                onChange={(e) => {
                  setPassphrase(e.target.value);
                  setLocalError(null);
                }}
              />
            )}
          </Field>
          <Field label="Repeat passphrase">
            {(c) => (
              <Input
                {...c}
                type="password"
                autoComplete="new-password"
                value={repeat}
                onChange={(e) => {
                  setRepeat(e.target.value);
                  setLocalError(null);
                }}
              />
            )}
          </Field>
          <label className="flex items-center gap-2 text-sm">
            <input
              type="checkbox"
              checked={includeS3Credentials}
              onChange={(e) => setIncludeS3Credentials(e.target.checked)}
            />
            Include S3 backup credentials in kit
          </label>
          <p className="border border-dashed border-border px-3 py-2 font-mono text-2xs text-muted-foreground">
            {RECOVER_COMMAND}
          </p>
          <FormError message={localError ?? act.error} />
          <DialogFooter>
            <Button type="button" variant="outline" onClick={close} disabled={act.pending}>
              Cancel
            </Button>
            <Button type="submit" disabled={act.pending}>
              {act.pending ? <Loader2Icon className="animate-spin" aria-hidden="true" /> : <DownloadIcon aria-hidden="true" />} Download .ark
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  );
}

function DeadManSwitchCard({
  api,
  initial,
  onChanged,
}: {
  api: ResourcesApi;
  initial: DeadManSwitch;
  onChanged: () => Promise<void>;
}) {
  const [enabled, setEnabled] = React.useState(initial.enabled);
  const [intervalText, setIntervalText] = React.useState(String(toNum(initial.intervalSeconds) ?? 60));
  const [url, setUrl] = React.useState("");
  const [intervalError, setIntervalError] = React.useState<string | null>(null);
  const [clearOpen, setClearOpen] = React.useState(false);
  const [testResult, setTestResult] = React.useState<DeadManSwitchTest | null>(null);
  const seededRef = React.useRef(false);
  const saveAct = useAction();
  const clearAct = useAction();
  const testAct = useAction();

  React.useEffect(() => {
    if (seededRef.current) return;
    seededRef.current = true;
    setEnabled(initial.enabled);
    setIntervalText(String(toNum(initial.intervalSeconds) ?? 60));
  }, [initial.enabled, initial.intervalSeconds]);

  function parseInterval(): number | null {
    const n = Number(intervalText.trim());
    if (!Number.isInteger(n) || n < 30 || n > 3600) return null;
    return n;
  }

  async function save(e: React.FormEvent) {
    e.preventDefault();
    setIntervalError(null);
    const intervalSeconds = parseInterval();
    if (intervalSeconds === null) {
      setIntervalError("Enter a whole number between 30 and 3600 seconds.");
      return;
    }
    const trimmedUrl = url.trim();
    const ok = await saveAct.runOk(
      () =>
        api.system.updateDeadManSwitch({
          enabled,
          intervalSeconds,
          ...(trimmedUrl ? { url: trimmedUrl } : {}),
          clearUrl: false,
        }),
      "Dead-man's switch saved",
    );
    if (ok) {
      setUrl("");
      await onChanged();
    }
  }

  async function clearSavedUrl() {
    const intervalSeconds = parseInterval() ?? 60;
    const ok = await clearAct.runOk(
      () => api.system.updateDeadManSwitch({ enabled: false, intervalSeconds, clearUrl: true }),
      "Heartbeat URL cleared",
    );
    if (ok) {
      setEnabled(false);
      setUrl("");
      setClearOpen(false);
      setTestResult(null);
      await onChanged();
    }
  }

  async function sendTest() {
    setTestResult(null);
    const result = await testAct.run(() => api.system.testDeadManSwitch());
    if (result) {
      setTestResult(result);
      await onChanged();
    }
  }

  const lastPingDate = toDate(initial.lastPingAt);
  const pingBadge =
    initial.lastPingOk === true ? (
      <Badge tone="success">ok</Badge>
    ) : initial.lastPingOk === false ? (
      <Badge tone="danger">failed</Badge>
    ) : (
      <Badge tone="neutral">not sent yet</Badge>
    );

  return (
    <div className="flex flex-col gap-3 border border-border bg-card p-4">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div>
          <h4 className="text-sm font-medium">Dead-man&apos;s switch</h4>
          <p className="text-xs text-muted-foreground">
            Pings an external HTTPS URL after verifying database connectivity. External monitors alert when pings stop.
          </p>
        </div>
        <div className="flex items-center gap-2 font-mono text-2xs text-muted-foreground">
          {pingBadge}
          {lastPingDate && <span>last ping {formatAgo(lastPingDate)}</span>}
        </div>
      </div>

      {initial.lastPingError && (
        <p role="note" className="border border-danger/60 bg-danger-soft px-3 py-2 text-xs text-danger">
          Last ping error: {initial.lastPingError}
        </p>
      )}

      <form onSubmit={save} className="grid max-w-2xl gap-4" noValidate>
        <label className="flex items-center gap-3 text-sm">
          <Switch checked={enabled} onCheckedChange={setEnabled} aria-label="Enable dead-man's switch" />
          Enable outbound heartbeat
        </label>
        <div className="grid gap-4 sm:grid-cols-[12rem_1fr]">
          <Field label="Interval (seconds)" hint="30 to 3600." error={intervalError ?? fieldError(saveAct.fields, "intervalSeconds")}>
            {(c) => (
              <Input
                {...c}
                type="number"
                min={30}
                max={3600}
                className="font-mono"
                value={intervalText}
                onChange={(e) => {
                  setIntervalText(e.target.value);
                  setIntervalError(null);
                }}
              />
            )}
          </Field>
          <Field
            label="Heartbeat URL"
            hint={
              initial.hasUrl
                ? `Saved for ${initial.targetHost ?? "configured host"}. Leave empty to keep the stored URL.`
                : "HTTPS URL of an external heartbeat monitor. Stored encrypted and never returned."
            }
            error={fieldError(saveAct.fields, "url")}
          >
            {(c) => (
              <Input
                {...c}
                type="password"
                autoComplete="new-password"
                placeholder={initial.hasUrl ? "••••••••••••••••" : "https://hc-ping.com/..."}
                value={url}
                onChange={(e) => setUrl(e.target.value)}
              />
            )}
          </Field>
        </div>

        <FormError message={saveAct.error ?? clearAct.error ?? testAct.error} />

        {testResult && (
          <p role="status" className="flex flex-wrap items-center gap-2 text-xs">
            <Badge tone={testResult.ok ? "success" : "danger"}>{testResult.ok ? "test ok" : "test failed"}</Badge>
            <span className="font-mono text-muted-foreground">
              {testResult.statusCode !== null ? `HTTP ${testResult.statusCode}` : "no HTTP status"}
              {toDate(testResult.testedAt) ? ` · ${formatAgo(testResult.testedAt)}` : ""}
            </span>
            {testResult.error && <span className="text-danger">{testResult.error}</span>}
          </p>
        )}

        <div className="flex flex-wrap items-center gap-2">
          <Button type="submit" size="sm" disabled={saveAct.pending || clearAct.pending}>
            {saveAct.pending && <Loader2Icon className="animate-spin" aria-hidden="true" />} Save switch
          </Button>
          <Button type="button" size="sm" variant="outline" onClick={() => void sendTest()} disabled={testAct.pending || !initial.hasUrl}>
            {testAct.pending ? <Loader2Icon className="animate-spin" aria-hidden="true" /> : <SendIcon aria-hidden="true" />} Send test ping
          </Button>
          {initial.hasUrl && (
            <Button type="button" size="sm" variant="outline" onClick={() => setClearOpen(true)} disabled={clearAct.pending}>
              <Trash2Icon aria-hidden="true" /> Clear URL
            </Button>
          )}
        </div>
      </form>

      {clearOpen && (
        <Dialog open onOpenChange={(o) => !o && !clearAct.pending && setClearOpen(false)}>
          <DialogContent>
            <DialogHeader>
              <DialogTitle>Clear saved heartbeat URL?</DialogTitle>
              <DialogDescription>
                This removes the encrypted URL{initial.targetHost ? ` for ${initial.targetHost}` : ""} and disables outbound dead-man&apos;s switch heartbeats.
              </DialogDescription>
            </DialogHeader>
            <FormError message={clearAct.error} />
            <DialogFooter>
              <Button type="button" variant="outline" onClick={() => setClearOpen(false)} disabled={clearAct.pending}>
                Cancel
              </Button>
              <Button type="button" variant="destructive" onClick={() => void clearSavedUrl()} disabled={clearAct.pending}>
                {clearAct.pending && <Loader2Icon className="animate-spin" aria-hidden="true" />} Confirm clear
              </Button>
            </DialogFooter>
          </DialogContent>
        </Dialog>
      )}
    </div>
  );
}

function DoctorPanel({ api }: { api: ResourcesApi }) {
  const [open, setOpen] = React.useState(false);
  const [report, setReport] = React.useState<DoctorResponse | null>(null);
  const act = useAction();

  async function runDiagnostics() {
    const res = await act.run(() => api.system.doctor());
    if (res) setReport(res);
  }

  function toggle() {
    const next = !open;
    setOpen(next);
    if (next && !report && !act.pending) {
      void runDiagnostics();
    }
  }

  return (
    <div className="border border-border bg-card">
      <div className="flex flex-wrap items-center justify-between gap-2 px-4 py-3">
        <button
          type="button"
          className="focus-ring flex items-center gap-2 text-left text-sm font-medium"
          aria-expanded={open}
          aria-controls="doctor-diagnostics-panel"
          onClick={toggle}
        >
          {open ? <ChevronDownIcon className="size-4 text-muted-foreground" aria-hidden="true" /> : <ChevronRightIcon className="size-4 text-muted-foreground" aria-hidden="true" />}
          <StethoscopeIcon className="size-4 text-lime" aria-hidden="true" />
          Diagnostics (Doctor)
          {report && <Badge tone={checkTone(report.status)}>{doctorStatusLabel(report.status)}</Badge>}
        </button>
        <Button size="sm" variant="outline" onClick={() => { setOpen(true); void runDiagnostics(); }} disabled={act.pending}>
          {act.pending ? <Loader2Icon className="animate-spin" aria-hidden="true" /> : <RefreshCwIcon aria-hidden="true" />} Run diagnostics
        </Button>
      </div>
      {open && (
        <div id="doctor-diagnostics-panel" className="flex flex-col gap-3 border-t border-border px-4 py-3">
          <FormError message={act.error} />
          {!report && act.pending && <Skeleton className="h-20 w-full" />}
          {report && (
            <>
              <p className="font-mono text-2xs text-muted-foreground">
                Checked {formatAgo(report.checkedAt)} ({formatDateTime(report.checkedAt)})
              </p>
              <ul aria-label="Diagnostic checks" className="border border-border bg-background">
                {report.checks.map((c) => (
                  <li key={c.id} className="flex flex-wrap items-start gap-2.5 border-b border-border px-3 py-2 text-xs last:border-b-0">
                    <Badge tone={checkTone(c.status)}>{doctorStatusLabel(c.status)}</Badge>
                    <div className="min-w-0 flex-1">
                      <p className="font-medium text-foreground">{c.name}</p>
                      <p className="text-muted-foreground">{c.message}</p>
                    </div>
                  </li>
                ))}
              </ul>
            </>
          )}
        </div>
      )}
    </div>
  );
}

function ResilienceBody({ data, api, onRefresh }: { data: ResilienceOverview; api: ResourcesApi; onRefresh: () => Promise<void> }) {
  const [kitOpen, setKitOpen] = React.useState(false);
  const confirmAct = useAction();
  const verifyAct = useAction();

  const ready = toNum(data.readyCount) ?? 0;
  const total = toNum(data.totalChecks) ?? 0;
  const percent = total > 0 ? Math.min(100, Math.round((ready / total) * 100)) : 0;

  const currentVersion = toNum(data.masterKeyVersion) ?? 1;
  const keyCount = toNum(data.masterKeyCount) ?? 1;
  const confirmedVersion = toNum(data.masterKeyConfirmedVersion);
  const confirmedDate = toDate(data.masterKeyConfirmedAt);
  const keyConfirmed = confirmedDate !== null && confirmedVersion === currentVersion;

  const lastVerify = data.lastVerify;
  const verifyDate = lastVerify ? toDate(lastVerify.at) : null;
  const offSiteDate = toDate(data.lastOffSiteBackupAt);
  const workloadRoles = data.localServerRoles.filter((r) => r === "worker" || r === "build");

  async function confirmKey() {
    const ok = await confirmAct.runOk(() => api.system.confirmMasterKey(), "Master key backup confirmed");
    if (ok) await onRefresh();
  }

  async function verifyNow() {
    const ok = await verifyAct.runOk(() => api.system.verifyBackupPolicy(), "Restore verification drill queued");
    if (ok) await onRefresh();
  }

  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-col gap-2 border border-border bg-card p-4">
        <div className="flex flex-wrap items-center justify-between gap-2 text-xs">
          <span className="flex items-center gap-2 font-medium text-foreground">
            <ShieldCheckIcon className="size-4 text-lime" aria-hidden="true" /> Readiness
          </span>
          <span className="font-mono text-muted-foreground tabular-nums">
            {ready} / {total} ready
          </span>
        </div>
        <div
          role="progressbar"
          aria-label="Resilience readiness"
          aria-valuemin={0}
          aria-valuemax={total}
          aria-valuenow={ready}
          className="h-1.5 w-full overflow-hidden border border-border bg-background"
        >
          <div className={ready >= total && total > 0 ? "h-full bg-success" : "h-full bg-primary"} style={{ width: `${percent}%` }} />
        </div>
      </div>

      {data.masterHasWorkloadRoles && (toNum(data.activeServerCount) ?? 0) >= 2 && data.localServerId && (
        <div role="note" className="flex flex-wrap items-start justify-between gap-3 border border-warning/70 bg-warning-soft px-4 py-3 text-xs">
          <div className="flex items-start gap-2">
            <AlertTriangleIcon className="mt-0.5 size-4 shrink-0 text-warning" aria-hidden="true" />
            <div>
              <p className="font-medium text-warning">Control-plane host carries workload roles</p>
              <p className="text-foreground">
                {data.localServerRoles.length === 0 ? (
                  <>The <span className="font-mono">local</span> (<span className="font-mono">master</span>) server has no roles assigned, so new workloads and builds may still land on it.</>
                ) : (
                  <>
                    The <span className="font-mono">local</span> (<span className="font-mono">master</span>) server still carries{" "}
                    <span className="font-mono">{workloadRoles.join(", ") || data.localServerRoles.join(", ")}</span>{" "}
                    {workloadRoles.length === 1 ? "role" : "roles"}.
                  </>
                )}{" "}
                With {toNum(data.activeServerCount) ?? 2} active servers, keep the control-plane host dedicated where possible.
              </p>
            </div>
          </div>
          <Button size="sm" variant="outline" asChild>
            <DetailLink href={`/servers/${encodeURIComponent(data.localServerId)}#settings`}>Open server settings</DetailLink>
          </Button>
        </div>
      )}

      <FormError message={confirmAct.error ?? verifyAct.error} />

      <div className="grid gap-4 lg:grid-cols-2">
        <div className="flex flex-col gap-3 border border-border bg-card p-4">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <h4 className="text-sm font-medium">Master key &amp; recovery kit</h4>
            <Badge tone={keyConfirmed ? "success" : "warning"}>{keyConfirmed ? "confirmed" : "unconfirmed"}</Badge>
          </div>
          <p className="font-mono text-xs text-muted-foreground">
            Keyring v{currentVersion} ({keyCount} {keyCount === 1 ? "key" : "keys"})
            {keyConfirmed && confirmedDate && ` · confirmed ${formatAgo(confirmedDate)}`}
            {!keyConfirmed && confirmedDate && confirmedVersion !== null && ` · previously confirmed for v${confirmedVersion}`}
          </p>
          <div className="flex flex-wrap gap-2">
            <Button size="sm" variant="outline" onClick={() => void confirmKey()} disabled={confirmAct.pending}>
              {confirmAct.pending ? <Loader2Icon className="animate-spin" aria-hidden="true" /> : <CheckCircle2Icon aria-hidden="true" />} I have saved the master key
            </Button>
            <Button size="sm" onClick={() => setKitOpen(true)}>
              <DownloadIcon aria-hidden="true" /> Export recovery kit
            </Button>
          </div>
          <div className="flex flex-wrap items-center gap-2 border border-dashed border-border px-2.5 py-1.5 text-2xs text-muted-foreground">
            <span className="font-mono text-foreground">{RECOVER_COMMAND}</span>
            <CopyButton text={RECOVER_COMMAND} label="Copy" />
          </div>
        </div>

        <div className="flex flex-col gap-3 border border-border bg-card p-4">
          <div className="flex flex-wrap items-center justify-between gap-2">
            <h4 className="text-sm font-medium">Off-site backup &amp; restore drill</h4>
            {!data.hasOffSiteBackupPolicy ? (
              <Badge tone="warning">not configured</Badge>
            ) : !data.offSiteBackupEnabled ? (
              <Badge tone="warning">disabled</Badge>
            ) : data.lastOffSiteBackupStatus ? (
              <Badge tone={checkTone(data.lastOffSiteBackupStatus)}>{data.lastOffSiteBackupStatus}</Badge>
            ) : (
              <Badge tone="neutral">pending</Badge>
            )}
          </div>
          <p className="font-mono text-xs text-muted-foreground">
            {data.hasOffSiteBackupPolicy ? (
              offSiteDate ? `Last control-plane backup ${formatAgo(offSiteDate)} (${formatDateTime(offSiteDate)})` : "No off-site control-plane backup completed yet."
            ) : (
              <>
                No off-site backup policy configured.{" "}
                <Link href="/settings#backups" className="underline underline-offset-2 text-foreground hover:text-lime">
                  Configure in Backups
                </Link>
              </>
            )}
          </p>
          <div className="border border-border bg-background px-3 py-2 text-xs">
            {!lastVerify ? (
              <p className="text-muted-foreground">No restore verification drill recorded yet.</p>
            ) : (
              <div className="flex flex-col gap-1">
                <p className="flex flex-wrap items-center gap-2">
                  <Badge tone={checkTone(lastVerify.status)}>drill: {lastVerify.status}</Badge>
                  {verifyDate && <span className="font-mono text-2xs text-muted-foreground">{formatAgo(verifyDate)} ({formatDateTime(verifyDate)})</span>}
                </p>
                <p className="font-mono text-2xs text-muted-foreground">
                  {lastVerify.pgRestoreChecked
                    ? `pg_restore --list verified${lastVerify.archiveEntries !== null ? ` · ${lastVerify.archiveEntries} entries` : ""}`
                    : "pg_restore unavailable; decryption and SHA-256 verified"}
                  {lastVerify.rawSizeBytes !== null ? ` · ${formatBytes(lastVerify.rawSizeBytes)}` : ""}
                </p>
                {lastVerify.error && <p className="text-danger">{lastVerify.error}</p>}
              </div>
            )}
          </div>
          <div>
            <Button size="sm" variant="outline" onClick={() => void verifyNow()} disabled={verifyAct.pending || !data.hasOffSiteBackupPolicy}>
              {verifyAct.pending ? <Loader2Icon className="animate-spin" aria-hidden="true" /> : <PlayIcon aria-hidden="true" />} Verify backup now
            </Button>
          </div>
        </div>
      </div>

      <DeadManSwitchCard api={api} initial={data.deadManSwitch} onChanged={onRefresh} />

      {data.expiringAgents.length > 0 && (
        <div className="flex flex-col gap-2 border border-warning/70 bg-card p-4">
          <h4 className="text-sm font-medium text-warning">Expiring agent certificates</h4>
          <ul aria-label="Expiring agent certificates" className="border border-border bg-background">
            {data.expiringAgents.map((a) => {
              const days = toNum(a.daysRemaining) ?? 0;
              return (
                <li key={a.serverId} className="flex flex-wrap items-center justify-between gap-2 border-b border-border px-3 py-2 text-xs last:border-b-0">
                  <div className="flex flex-wrap items-center gap-2">
                    <span className="font-medium text-foreground">{a.name}</span>
                    {a.expired ? (
                      <Badge tone="danger">expired</Badge>
                    ) : (
                      <Badge tone={days <= 2 ? "danger" : "warning"}>{days} day{days === 1 ? "" : "s"} remaining</Badge>
                    )}
                    {toDate(a.expiresAt) && <span className="font-mono text-2xs text-muted-foreground">{formatDateTime(a.expiresAt)}</span>}
                  </div>
                  <DetailLink href={`/servers/${encodeURIComponent(a.serverId)}`} className="font-mono text-2xs underline underline-offset-2 hover:text-lime">
                    Open server
                  </DetailLink>
                </li>
              );
            })}
          </ul>
        </div>
      )}

      <DoctorPanel api={api} />

      {kitOpen && <RecoveryKitDialog api={api} onClose={() => setKitOpen(false)} />}
    </div>
  );
}

/** Settings > System > Resilience & Recovery (ADR 0014): readiness checklist, ARK1 recovery kit, verify drill, dead-man's switch, expiring certs and doctor diagnostics. */
export function ResilienceSection({ api = resourcesApi, pollMs = 30_000, index = "03" }: { api?: ResourcesApi; pollMs?: number; index?: string }) {
  const resilience = usePolled((signal) => api.system.resilience({ signal }), "system-resilience", { intervalMs: pollMs });
  const data = resilience.data;
  const ready = data ? toNum(data.readyCount) ?? 0 : 0;
  const total = data ? toNum(data.totalChecks) ?? 0 : 0;

  return (
    <section id="resilience" aria-labelledby="resilience-title" className="flex flex-col gap-4">
      <SectionTitle
        index={index}
        actions={data ? <Badge tone={ready >= total && total > 0 ? "success" : "warning"}>{ready}/{total} ready</Badge> : undefined}
      >
        <span id="resilience-title">Resilience &amp; recovery</span>
      </SectionTitle>
      {resilience.error && !data && <ErrorPanel error={resilience.error} onRetry={() => void resilience.refresh()} title="Could not load resilience status" />}
      {!data && !resilience.error && <Skeleton className="h-32 w-full" />}
      {data && <ResilienceBody data={data} api={api} onRefresh={resilience.refresh} />}
    </section>
  );
}
