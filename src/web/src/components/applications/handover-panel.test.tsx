import * as React from "react";
import { describe, expect, it, vi } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { fakeApi, makeJob, problem } from "@/test/servers-fixtures";
import { fakeResources } from "@/test/resources-fixtures";
import { HandoverPanel } from "./handover-panel";

const dto = (over: Record<string, unknown> = {}) => ({
  state: "coolify",
  canSwitch: true,
  blockers: [],
  data: null,
  warnings: [],
  sites: ["https://hub.example.com"],
  former: [{ name: "client-abc-1", service: "client", image: "a", running: true, routed: true, dataPaths: [] }],
  ...over,
});

function setup(handover: Record<string, unknown>) {
  const api = fakeResources({ handover });
  render(<HandoverPanel id="app-1" api={api} servers={fakeApi({ job: vi.fn().mockResolvedValue(makeJob({ id: "j1", status: "succeeded" })) })} />);
  return userEvent.setup();
}

describe("HandoverPanel", () => {
  it("switches, follows the job and then offers the way back", async () => {
    const get = vi.fn().mockResolvedValueOnce(dto()).mockResolvedValue(dto({ state: "aethera", canSwitch: false }));
    const switchTo = vi.fn().mockResolvedValue({ id: "j1" });
    const revert = vi.fn().mockResolvedValue({ id: "j2" });
    const user = setup({ get, switch: switchTo, revert });
    expect(await screen.findByText("served by Coolify")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Back to Coolify" })).not.toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: "Switch to Aethera" }));
    expect(switchTo).toHaveBeenCalledWith("app-1", false);
    expect(await screen.findByText("served by Aethera")).toBeInTheDocument();
    const back = await screen.findByRole("button", { name: "Back to Coolify" });
    await waitFor(() => expect(back).toBeEnabled());
    await user.click(back);
    expect(revert).toHaveBeenCalledWith("app-1");
  });

  it("says what is in the way instead of offering the switch", async () => {
    setup({ get: vi.fn().mockResolvedValue(dto({ canSwitch: false, blockers: ["Deploy the application in Aethera first."] })) });
    expect(await screen.findByText("Deploy the application in Aethera first.")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Switch to Aethera" })).toBeDisabled();
  });

  it("needs a decision about data that stays behind", async () => {
    const switchTo = vi.fn().mockResolvedValue({ id: "j1" });
    const user = setup({ get: vi.fn().mockResolvedValue(dto({ data: "Coolify's copy keeps data on the server that is not in Aethera: /app/uploads." })), switch: switchTo });
    const button = await screen.findByRole("button", { name: "Switch to Aethera" });
    expect(button).toBeDisabled();
    await user.click(screen.getByRole("checkbox", { name: "Switch without this data" }));
    await user.click(button);
    expect(switchTo).toHaveBeenCalledWith("app-1", true);
  });

  it("shows a refusal of the API", async () => {
    const user = setup({ get: vi.fn().mockResolvedValue(dto()), switch: vi.fn().mockRejectedValue(problem(409, "handover.blocked", "Coolify's proxy does not run on this server.")) });
    await user.click(await screen.findByRole("button", { name: "Switch to Aethera" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("does not run on this server");
  });
});
