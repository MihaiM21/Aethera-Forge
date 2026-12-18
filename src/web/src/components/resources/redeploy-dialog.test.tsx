import * as React from "react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { navigateTo } from "@/lib/navigate";
import { RedeployDialog } from "./redeploy-dialog";

vi.mock("@/lib/navigate", () => ({ navigateTo: vi.fn() }));

beforeEach(() => vi.mocked(navigateTo).mockClear());

function setup(start = vi.fn().mockResolvedValue({ id: "d-9" }), onOpenChange = vi.fn()) {
  render(<RedeployDialog open onOpenChange={onOpenChange} what="Ports saved" note="Open connections are dropped." start={start} />);
  return { start, onOpenChange, user: userEvent.setup() };
}

describe("RedeployDialog", () => {
  it("explains that the saved change is not active yet", () => {
    setup();
    expect(screen.getByRole("dialog", { name: "Redeploy to apply" })).toBeInTheDocument();
    expect(screen.getByText(/Ports saved, but not active yet/)).toBeInTheDocument();
    expect(screen.getByText("Open connections are dropped.")).toBeInTheDocument();
  });

  it("starts the deployment and goes to it", async () => {
    const { start, user } = setup();
    await user.click(screen.getByRole("button", { name: "Redeploy now" }));
    expect(start).toHaveBeenCalledTimes(1);
    expect(navigateTo).toHaveBeenCalledWith("/deployments/d-9");
  });

  it("does nothing but close on Later", async () => {
    const { start, onOpenChange, user } = setup();
    await user.click(screen.getByRole("button", { name: "Later" }));
    expect(onOpenChange).toHaveBeenCalledWith(false);
    expect(start).not.toHaveBeenCalled();
    expect(navigateTo).not.toHaveBeenCalled();
  });

  it("stays open and shows why when the deployment could not be queued", async () => {
    const { user } = setup(vi.fn().mockRejectedValue(new Error("The server is offline.")));
    await user.click(screen.getByRole("button", { name: "Redeploy now" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("The server is offline.");
    expect(navigateTo).not.toHaveBeenCalled();
    expect(screen.getByRole("button", { name: "Redeploy now" })).toBeEnabled();
  });
});
