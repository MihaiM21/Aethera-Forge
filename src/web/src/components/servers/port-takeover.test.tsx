import * as React from "react";
import { describe, expect, it, vi } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { fakeApi, makeJob, makeServer, problem } from "@/test/servers-fixtures";
import { PortTakeoverPanel } from "./port-takeover";

const site = (over: Record<string, unknown> = {}) => ({
  host: "hub.example.com",
  path: "/",
  https: true,
  readiness: "ready",
  reason: null,
  workloadId: "a1",
  workloadName: "Hub",
  workloadKind: "application",
  certificateUntil: "2027-03-01T00:00:00Z",
  ...over,
});
const dto = (over: Record<string, unknown> = {}) => ({ holder: "coolify", sites: [site()], blockers: [], warnings: [], ...over });

function setup(takeover: Record<string, unknown>) {
  const server = makeServer({ proxyHttpPort: 18080, proxyHttpsPort: 18443 });
  const onChanged = vi.fn();
  const api = fakeApi({ takeover, job: vi.fn().mockResolvedValue(makeJob({ id: "j1", status: "succeeded" })) });
  const { container } = render(<PortTakeoverPanel server={server} api={api} onChanged={onChanged} />);
  return { server, onChanged, container, user: userEvent.setup() };
}

const takeButton = () => screen.findByRole("button", { name: "Take over ports 80 and 443" });

describe("PortTakeoverPanel", () => {
  it("takes the ports over, follows the job and then offers the way back", async () => {
    const get = vi.fn().mockResolvedValueOnce(dto()).mockResolvedValue(dto({ holder: "aethera", sites: [] }));
    const start = vi.fn().mockResolvedValue({ id: "j1" });
    const revert = vi.fn().mockResolvedValue({ id: "j2" });
    const { server, onChanged, user } = setup({ get, start, revert });
    expect(await screen.findByText(/certificate until 1 Mar 2027/)).toBeInTheDocument();
    await user.click(await takeButton());
    expect(start).toHaveBeenCalledWith(server.id, false);
    const back = await screen.findByRole("button", { name: "Give the ports back to Coolify" });
    await waitFor(() => expect(back).toBeEnabled());
    expect(onChanged).toHaveBeenCalled();
    await user.click(back);
    expect(revert).toHaveBeenCalledWith(server.id);
  });

  it("adds missing addresses before anything else", async () => {
    const prepare = vi.fn().mockResolvedValue({ domains: ["hub.example.com"], deployments: [{ workloadId: "a1", name: "Hub", deploymentId: "d1", jobId: "j9" }], problems: ["x.example.com: taken"] });
    const { server, user } = setup({ get: vi.fn().mockResolvedValue(dto({ sites: [site({ readiness: "prepare", reason: "Hub does not have this address here yet." })] })), prepare });
    expect(await takeButton()).toBeDisabled();
    await user.click(screen.getByRole("button", { name: "Prepare the sites" }));
    expect(prepare).toHaveBeenCalledWith(server.id);
    expect(await screen.findByRole("link", { name: "Hub is being deployed" })).toHaveAttribute("href", "/deployments/d1");
    expect(screen.getByText("x.example.com: taken")).toBeInTheDocument();
  });

  it("needs a yes for sites that stop working", async () => {
    const start = vi.fn().mockResolvedValue({ id: "j1" });
    const { server, user } = setup({ get: vi.fn().mockResolvedValue(dto({ sites: [site(), site({ host: "shop.example.com", readiness: "coolify", reason: "Shop is still in Coolify." })] })), start });
    const button = await takeButton();
    expect(button).toBeDisabled();
    await user.click(screen.getByRole("checkbox", { name: "Let these sites stop working" }));
    await user.click(button);
    expect(start).toHaveBeenCalledWith(server.id, true);
  });

  it("says what is in the way and shows a refusal", async () => {
    setup({ get: vi.fn().mockResolvedValue(dto({ blockers: ["Enter an email for Let's Encrypt first."] })) });
    expect(await screen.findByText(/Enter an email/)).toBeInTheDocument();
    expect(await takeButton()).toBeDisabled();
  });

  it("shows an error of the API", async () => {
    const { user } = setup({ get: vi.fn().mockResolvedValue(dto()), start: vi.fn().mockRejectedValue(problem(409, "takeover.sites", "These sites would stop working: a.")) });
    await user.click(await takeButton());
    expect(await screen.findByRole("alert")).toHaveTextContent("would stop working");
  });

  it("is not there on a server without Coolify", async () => {
    const get = vi.fn().mockResolvedValue(dto({ holder: "none", sites: [] }));
    const { container } = setup({ get });
    await waitFor(() => expect(get).toHaveBeenCalled());
    expect(container).toBeEmptyDOMElement();
  });
});
