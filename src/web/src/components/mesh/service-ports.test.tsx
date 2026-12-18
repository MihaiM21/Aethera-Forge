import * as React from "react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { RedeployPromptProvider } from "@/components/resources/redeploy-prompt";
import { fakeResources } from "@/test/resources-fixtures";
import { navigateTo } from "@/lib/navigate";
import { ServicePorts } from "./service-ports";

vi.mock("@/lib/navigate", () => ({ navigateTo: vi.fn() }));

beforeEach(() => vi.mocked(navigateTo).mockClear());

const service = {
  id: "sv-1",
  serverId: "srv-1",
  slug: "db",
  runtime: { ports: [{ containerPort: 5432, protocol: "tcp", isHttp: false, publishedPort: null, bindScope: "public" }] },
} as never;

function setup(over: { deployed?: boolean; update?: ReturnType<typeof vi.fn> } = {}) {
  const update = over.update ?? vi.fn().mockResolvedValue({});
  const deploy = vi.fn().mockResolvedValue({ id: "d-9" });
  const onSaved = vi.fn();
  const api = fakeResources({ services: { update, deploy } });
  render(
    <RedeployPromptProvider kind="services" id="sv-1" deployed={over.deployed ?? true} api={api}>
      <ServicePorts service={service} api={api} onSaved={onSaved} />
    </RedeployPromptProvider>,
  );
  return { update, deploy, onSaved, user: userEvent.setup() };
}

describe("ServicePorts", () => {
  it("offers to redeploy after a changed port was saved, because the running container keeps the old ones", async () => {
    const { update, deploy, onSaved, user } = setup();
    await user.type(screen.getByLabelText("Published port for 5432"), "1000");
    await user.click(screen.getByRole("button", { name: "Save ports" }));

    await waitFor(() => expect(update).toHaveBeenCalledWith("sv-1", { runtime: { ports: [{ containerPort: 5432, protocol: "tcp", isHttp: false, publishedPort: 1000, bindScope: "public" }] } }));
    expect(onSaved).toHaveBeenCalled();
    expect(await screen.findByRole("dialog", { name: "Redeploy to apply" })).toHaveTextContent("Ports saved, but not active yet");

    await user.click(screen.getByRole("button", { name: "Redeploy now" }));
    expect(deploy).toHaveBeenCalledWith("sv-1");
    expect(navigateTo).toHaveBeenCalledWith("/deployments/d-9");
  });

  it("lets the user redeploy later", async () => {
    const { deploy, user } = setup();
    await user.type(screen.getByLabelText("Published port for 5432"), "1000");
    await user.click(screen.getByRole("button", { name: "Save ports" }));
    await user.click(await screen.findByRole("button", { name: "Later" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
    expect(deploy).not.toHaveBeenCalled();
  });

  it("does not ask again for a save that changes nothing", async () => {
    const { update, user } = setup();
    await user.type(screen.getByLabelText("Published port for 5432"), "1000");
    await user.click(screen.getByRole("button", { name: "Save ports" }));
    await user.click(await screen.findByRole("button", { name: "Later" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());

    await user.click(screen.getByRole("button", { name: "Save ports" }));
    await waitFor(() => expect(update).toHaveBeenCalledTimes(2));
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("asks again when the scope of a published port changes", async () => {
    const { user } = setup();
    await user.type(screen.getByLabelText("Published port for 5432"), "1000");
    await user.click(screen.getByRole("button", { name: "Save ports" }));
    await user.click(await screen.findByRole("button", { name: "Later" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());

    await user.selectOptions(screen.getByLabelText("Listens on for 5432"), "loopback");
    await user.click(screen.getByRole("button", { name: "Save ports" }));
    expect(await screen.findByRole("dialog", { name: "Redeploy to apply" })).toBeInTheDocument();
  });

  it("does not ask for a service that never ran: its first deploy applies the ports", async () => {
    const { update, user } = setup({ deployed: false });
    await user.type(screen.getByLabelText("Published port for 5432"), "1000");
    await user.click(screen.getByRole("button", { name: "Save ports" }));
    await waitFor(() => expect(update).toHaveBeenCalled());
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("does not ask when the save failed", async () => {
    const { user, onSaved } = setup({ update: vi.fn().mockRejectedValue(new Error("Port 1000 is reserved.")) });
    await user.type(screen.getByLabelText("Published port for 5432"), "1000");
    await user.click(screen.getByRole("button", { name: "Save ports" }));
    expect(await screen.findByText("Port 1000 is reserved.")).toBeInTheDocument();
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    expect(onSaved).not.toHaveBeenCalled();
  });
});
