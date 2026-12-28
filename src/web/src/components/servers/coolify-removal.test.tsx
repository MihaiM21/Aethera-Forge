import * as React from "react";
import { describe, expect, it, vi } from "vitest";
import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { fakeApi, makeJob, makeServer } from "@/test/servers-fixtures";
import { CoolifyRemovalPanel } from "./coolify-removal";

const resource = (over: Record<string, unknown> = {}) => ({
  id: "db1", name: "Main db", state: "moved", needsConsent: false, reason: null, workloadId: "s1", workloadKind: "service", containers: ["db1"], ...over,
});
const dto = (over: Record<string, unknown> = {}) => ({
  presence: "installed", resources: [resource()], platform: ["coolify", "coolify-db"], volumes: [], archives: 0, archivesBytes: 0,
  archivesPath: "/var/lib/aethera/backups/coolify", folders: [], blockers: [], warnings: [], ...over,
});

function setup(coolify: Record<string, unknown>) {
  const server = makeServer({ name: "edge-1" });
  const { container } = render(<CoolifyRemovalPanel server={server} api={fakeApi({ coolify, job: vi.fn().mockResolvedValue(makeJob({ id: "j1", status: "succeeded" })) })} />);
  return { server, container, user: userEvent.setup() };
}

async function confirm(user: ReturnType<typeof userEvent.setup>, button: string) {
  const dialog = await screen.findByRole("dialog");
  const yes = within(dialog).getByRole("button", { name: button });
  expect(yes).toBeDisabled();
  await user.type(within(dialog).getByRole("textbox"), "edge-1");
  await user.click(yes);
  return dialog;
}

describe("CoolifyRemovalPanel", () => {
  it("removes the containers after the server's name was typed", async () => {
    const remove = vi.fn().mockResolvedValue({ id: "j1" });
    const { server, user } = setup({ get: vi.fn().mockResolvedValue(dto()), remove });
    await user.click(await screen.findByRole("button", { name: "Remove Coolify" }));
    expect(remove).not.toHaveBeenCalled();
    await confirm(user, "Remove");
    await waitFor(() => expect(remove).toHaveBeenCalledWith(server.id, "edge-1", []));
  });

  it("needs a tick for every single thing that would be lost", async () => {
    const remove = vi.fn().mockResolvedValue({ id: "j1" });
    const lost = [resource({ id: "a", name: "Shop", state: "active", needsConsent: true, reason: "It runs." }), resource({ id: "b", name: "Old", state: "unmoved", needsConsent: true, reason: "It keeps data." })];
    const { server, user } = setup({ get: vi.fn().mockResolvedValue(dto({ resources: [...lost, resource()] })), remove });
    const button = await screen.findByRole("button", { name: "Remove Coolify" });
    await user.click(screen.getByRole("checkbox", { name: "Remove Shop anyway" }));
    expect(button).toBeDisabled();
    await user.click(screen.getByRole("checkbox", { name: "Remove Old anyway" }));
    await user.click(button);
    expect(await screen.findByText(/also removes Shop, Old/)).toBeInTheDocument();
    await confirm(user, "Remove");
    await waitFor(() => expect(remove).toHaveBeenCalledWith(server.id, "edge-1", ["a", "b"]));
  });

  it("offers nothing while the proxy still serves", async () => {
    setup({ get: vi.fn().mockResolvedValue(dto({ blockers: ["Coolify's proxy still has ports 80 and 443."] })) });
    expect(await screen.findByRole("button", { name: "Remove Coolify" })).toBeDisabled();
    expect(screen.getByText(/still has ports/)).toBeInTheDocument();
  });

  it("deletes the volumes that are ticked, and says which were never copied", async () => {
    const removeVolumes = vi.fn().mockResolvedValue({ id: "j1" });
    const volumes = [
      { name: "pg-old", owner: "Main db", path: "/data", sizeBytes: 1048576, copied: true },
      { name: "coolify-db", owner: "Coolify", path: "/data", sizeBytes: null, copied: false },
      { name: "keep-me", owner: "Shop", path: "/data", sizeBytes: 1, copied: false },
    ];
    const { server, user } = setup({ get: vi.fn().mockResolvedValue(dto({ presence: "leftovers", resources: [], platform: [], volumes })), removeVolumes });
    // Only what has a copy in Aethera is chosen by itself.
    expect(await screen.findByRole("checkbox", { name: "Delete keep-me" })).not.toBeChecked();
    expect(screen.getByRole("button", { name: "Delete 1 volume" })).toBeInTheDocument();
    await user.click(screen.getByRole("checkbox", { name: "Delete coolify-db" }));
    await user.click(screen.getByRole("button", { name: "Delete 2 volumes" }));
    expect(await screen.findByText(/1 of them was never copied to Aethera: an encrypted archive is made first/)).toBeInTheDocument();
    await confirm(user, "Delete");
    await waitFor(() => expect(removeVolumes).toHaveBeenCalledWith(server.id, "edge-1", ["pg-old", "coolify-db"]));
  });

  it("offers the archives last", async () => {
    const removeArchives = vi.fn().mockResolvedValue({ id: "j1" });
    const { server, user } = setup({ get: vi.fn().mockResolvedValue(dto({ presence: "leftovers", resources: [], archives: 3, archivesBytes: 2097152 })), removeArchives });
    expect(await screen.findByText(/3 encrypted archives/)).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Delete the archives" }));
    await confirm(user, "Delete");
    await waitFor(() => expect(removeArchives).toHaveBeenCalledWith(server.id, "edge-1"));
  });

  it("is not there without Coolify", async () => {
    const get = vi.fn().mockResolvedValue(dto({ presence: "none", resources: [] }));
    const { container } = setup({ get });
    await waitFor(() => expect(get).toHaveBeenCalled());
    expect(container).toBeEmptyDOMElement();
  });
});
