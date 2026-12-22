import * as React from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { fakeResources, NOW } from "@/test/resources-fixtures";
import type { ResilienceOverview } from "@/lib/resources/types";
import { ResilienceSection } from "./resilience-section";

function makeResilience(over: Partial<ResilienceOverview> = {}): ResilienceOverview {
  return {
    masterKeyVersion: 2,
    masterKeyCount: 2,
    masterKeyConfirmedAt: NOW,
    masterKeyConfirmedVersion: 1,
    hasOffSiteBackupPolicy: true,
    offSiteBackupEnabled: true,
    lastOffSiteBackupAt: NOW,
    lastOffSiteBackupStatus: "succeeded",
    lastVerify: {
      at: NOW,
      status: "succeeded",
      runId: "run-1",
      objectKey: "aethera/cp/20261222.pgdump.aeb",
      rawSizeBytes: 1_048_576,
      archiveEntries: 42,
      pgRestoreChecked: true,
      error: null,
    },
    deadManSwitch: {
      enabled: true,
      intervalSeconds: 120,
      hasUrl: true,
      targetHost: "hc-ping.com",
      lastPingAt: NOW,
      lastPingOk: true,
      lastPingError: null,
    },
    expiringAgents: [],
    masterHasWorkloadRoles: false,
    activeServerCount: 1,
    localServerId: "srv-local",
    localServerRoles: ["master"],
    readyCount: 3,
    totalChecks: 5,
    ...over,
  };
}

afterEach(() => {
  vi.restoreAllMocks();
});

describe("ResilienceSection", () => {
  it("shows readiness progress, confirms the master key and runs a restore verification drill", async () => {
    const resilience = vi.fn().mockResolvedValue(makeResilience());
    const confirmMasterKey = vi.fn().mockResolvedValue({ confirmedAt: NOW, masterKeyVersion: 2, confirmedByUserId: "u-1" });
    const verifyBackupPolicy = vi.fn().mockResolvedValue({ id: "job-1" });
    render(<ResilienceSection api={fakeResources({ system: { resilience, confirmMasterKey, verifyBackupPolicy } })} pollMs={60_000} />);

    expect(await screen.findByText("3 / 5 ready")).toBeInTheDocument();
    expect(screen.getByRole("progressbar", { name: "Resilience readiness" })).toHaveAttribute("aria-valuenow", "3");
    expect(screen.getByText(/previously confirmed for v1/)).toBeInTheDocument();
    expect(screen.getByText(/pg_restore --list verified · 42 entries/)).toBeInTheDocument();
    expect(screen.getByText(/sudo aethera recover --kit aethera-recovery-kit\.ark --from-s3/)).toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: /I have saved the master key/ }));
    await waitFor(() => expect(confirmMasterKey).toHaveBeenCalledTimes(1));

    await userEvent.click(screen.getByRole("button", { name: /Verify backup now/ }));
    await waitFor(() => expect(verifyBackupPolicy).toHaveBeenCalledTimes(1));
  });

  it("validates recovery kit passphrase and triggers a blob download", async () => {
    const exportRecoveryKit = vi.fn().mockResolvedValue({
      blob: new Blob([new Uint8Array([65, 82, 75, 49])], { type: "application/octet-stream" }),
      filename: "my-kit.ark",
    });
    const createObjectURL = vi.fn().mockReturnValue("blob:test-kit");
    const revokeObjectURL = vi.fn();
    Object.defineProperty(URL, "createObjectURL", { configurable: true, value: createObjectURL });
    Object.defineProperty(URL, "revokeObjectURL", { configurable: true, value: revokeObjectURL });
    const clickSpy = vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(() => {});

    render(<ResilienceSection api={fakeResources({ system: { resilience: vi.fn().mockResolvedValue(makeResilience()), exportRecoveryKit } })} pollMs={60_000} />);
    await userEvent.click(await screen.findByRole("button", { name: /Export recovery kit/ }));
    const dialog = await screen.findByRole("dialog");

    await userEvent.type(within(dialog).getByLabelText("Passphrase"), "short");
    await userEvent.type(within(dialog).getByLabelText("Repeat passphrase"), "short");
    await userEvent.click(within(dialog).getByRole("button", { name: /Download \.ark/ }));
    expect(await within(dialog).findByRole("alert")).toHaveTextContent("at least 12 characters");
    expect(exportRecoveryKit).not.toHaveBeenCalled();

    const pass = within(dialog).getByLabelText("Passphrase");
    const repeat = within(dialog).getByLabelText("Repeat passphrase");
    await userEvent.clear(pass);
    await userEvent.clear(repeat);
    await userEvent.type(pass, "correct-horse-battery");
    await userEvent.type(repeat, "different-battery-horse");
    await userEvent.click(within(dialog).getByRole("button", { name: /Download \.ark/ }));
    expect(await within(dialog).findByRole("alert")).toHaveTextContent("do not match");
    expect(exportRecoveryKit).not.toHaveBeenCalled();

    await userEvent.clear(repeat);
    await userEvent.type(repeat, "correct-horse-battery");
    await userEvent.click(within(dialog).getByLabelText("Include S3 backup credentials in kit"));
    await userEvent.click(within(dialog).getByRole("button", { name: /Download \.ark/ }));

    await waitFor(() => expect(exportRecoveryKit).toHaveBeenCalledWith({ passphrase: "correct-horse-battery", includeS3Credentials: true }));
    expect(createObjectURL).toHaveBeenCalledTimes(1);
    expect(clickSpy).toHaveBeenCalledTimes(1);
    await waitFor(() => expect(revokeObjectURL).toHaveBeenCalledWith("blob:test-kit"), { timeout: 2000 });
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
  });

  it("saves, tests and clears the dead-man's switch without expecting the stored URL back", async () => {
    const updateDeadManSwitch = vi.fn().mockResolvedValue(makeResilience().deadManSwitch);
    const testDeadManSwitch = vi.fn().mockResolvedValue({ ok: true, statusCode: 200, error: null, testedAt: NOW });
    const resilience = vi.fn().mockResolvedValue(makeResilience());
    render(<ResilienceSection api={fakeResources({ system: { resilience, updateDeadManSwitch, testDeadManSwitch } })} pollMs={60_000} />);

    expect(await screen.findByText(/Saved for hc-ping\.com/)).toBeInTheDocument();
    expect(screen.getByLabelText("Interval (seconds)")).toHaveValue(120);

    await userEvent.clear(screen.getByLabelText("Interval (seconds)"));
    await userEvent.type(screen.getByLabelText("Interval (seconds)"), "90");
    await userEvent.type(screen.getByLabelText("Heartbeat URL"), "https://example.test/hook");
    await userEvent.click(screen.getByRole("button", { name: /Save switch/ }));

    await waitFor(() =>
      expect(updateDeadManSwitch).toHaveBeenCalledWith({ enabled: true, intervalSeconds: 90, url: "https://example.test/hook", clearUrl: false }),
    );
    expect(screen.getByLabelText("Heartbeat URL")).toHaveValue("");

    await userEvent.click(screen.getByRole("button", { name: /Send test ping/ }));
    await waitFor(() => expect(testDeadManSwitch).toHaveBeenCalledTimes(1));
    expect(await screen.findByText("test ok")).toBeInTheDocument();
    expect(screen.getByText(/HTTP 200/)).toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: /Clear URL/ }));
    const confirmDialog = await screen.findByRole("dialog");
    await userEvent.click(within(confirmDialog).getByRole("button", { name: /Confirm clear/ }));
    await waitFor(() =>
      expect(updateDeadManSwitch).toHaveBeenLastCalledWith({ enabled: false, intervalSeconds: 90, clearUrl: true }),
    );
  });

  it("lists expiring agent certs, shows the dedicated-master notice and runs doctor diagnostics", async () => {
    const doctor = vi.fn().mockResolvedValue({
      checkedAt: NOW,
      status: "warn",
      checks: [
        { id: "db", name: "Database", status: "ok", message: "PostgreSQL reachable." },
        { id: "disk", name: "Disk", status: "warn", message: "85% used." },
        { id: "backup", name: "Backups", status: "fail", message: "No backup found." },
      ],
    });
    const data = makeResilience({
      masterHasWorkloadRoles: true,
      activeServerCount: 2,
      localServerRoles: ["master", "build"],
      expiringAgents: [
        { serverId: "srv-2", name: "edge-1", expiresAt: NOW, daysRemaining: 4, expired: false },
        { serverId: "srv-3", name: "old-1", expiresAt: NOW, daysRemaining: 0, expired: true },
      ],
    });
    render(<ResilienceSection api={fakeResources({ system: { resilience: vi.fn().mockResolvedValue(data), doctor } })} pollMs={60_000} />);

    expect(await screen.findByText("Control-plane host carries workload roles")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Open server settings" })).toHaveAttribute("href", "/servers/srv-local#settings");

    const certs = screen.getByRole("list", { name: "Expiring agent certificates" });
    expect(within(certs).getByText("4 days remaining")).toBeInTheDocument();
    expect(within(certs).getByText("expired")).toBeInTheDocument();
    expect(within(certs).getAllByRole("link", { name: "Open server" })[0]).toHaveAttribute("href", "/servers/srv-2");

    expect(doctor).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole("button", { name: /Diagnostics \(Doctor\)/ }));
    await waitFor(() => expect(doctor).toHaveBeenCalledTimes(1));
    const list = await screen.findByRole("list", { name: "Diagnostic checks" });
    expect(within(list).getByText("[OK]")).toBeInTheDocument();
    expect(within(list).getByText("[WARN]")).toBeInTheDocument();
    expect(within(list).getByText("[FAIL]")).toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: /Run diagnostics/ }));
    await waitFor(() => expect(doctor).toHaveBeenCalledTimes(2));
  });
});
