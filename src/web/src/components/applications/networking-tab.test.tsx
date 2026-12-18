import * as React from "react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { RedeployPromptProvider } from "@/components/resources/redeploy-prompt";
import { fakeResources } from "@/test/resources-fixtures";
import { navigateTo } from "@/lib/navigate";
import { NetworkingTab } from "./config-tabs";

vi.mock("@/lib/navigate", () => ({ navigateTo: vi.fn() }));

beforeEach(() => vi.mocked(navigateTo).mockClear());

const app = {
  id: "app-1",
  serverId: "srv-1",
  runtime: { ports: [{ containerPort: 3000, protocol: "tcp", isHttp: true, publishedPort: null, bindScope: "public" }] },
} as never;

function setup(over: { deployed?: boolean } = {}) {
  const update = vi.fn().mockResolvedValue({});
  const redeploy = vi.fn().mockResolvedValue({ id: "d-9" });
  const onSaved = vi.fn();
  const api = fakeResources({ applications: { update, redeploy } });
  render(
    <RedeployPromptProvider kind="applications" id="app-1" deployed={over.deployed ?? true} api={api}>
      <NetworkingTab app={app} api={api} onSaved={onSaved} />
    </RedeployPromptProvider>,
  );
  return { update, redeploy, onSaved, user: userEvent.setup() };
}

describe("NetworkingTab", () => {
  it("offers to redeploy after a changed port was saved", async () => {
    const { update, redeploy, onSaved, user } = setup();
    await user.type(screen.getByLabelText("Published port"), "8080");
    await user.click(screen.getByRole("button", { name: "Save ports" }));

    await waitFor(() => expect(update).toHaveBeenCalledWith("app-1", { runtime: { ports: [{ containerPort: 3000, protocol: "tcp", publishedPort: 8080, bindScope: "public", isHttp: true }] } }));
    expect(onSaved).toHaveBeenCalled();
    expect(await screen.findByRole("dialog", { name: "Redeploy to apply" })).toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Redeploy now" }));
    expect(redeploy).toHaveBeenCalledWith("app-1");
    expect(navigateTo).toHaveBeenCalledWith("/deployments/d-9");
  });

  it("does not ask for a save that changes nothing", async () => {
    const { update, user } = setup();
    await user.click(screen.getByRole("button", { name: "Save ports" }));
    await waitFor(() => expect(update).toHaveBeenCalled());
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("does not ask for an application that never ran", async () => {
    const { update, user } = setup({ deployed: false });
    await user.type(screen.getByLabelText("Published port"), "8080");
    await user.click(screen.getByRole("button", { name: "Save ports" }));
    await waitFor(() => expect(update).toHaveBeenCalled());
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });
});
