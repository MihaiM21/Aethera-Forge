import * as React from "react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { fakeResources } from "@/test/resources-fixtures";
import { navigateTo } from "@/lib/navigate";
import { RedeployPromptProvider, useRedeployAfterSave, useRedeployPrompt } from "./redeploy-prompt";

vi.mock("@/lib/navigate", () => ({ navigateTo: vi.fn() }));

beforeEach(() => vi.mocked(navigateTo).mockClear());

function Ask({ what = "Variable saved" }: { what?: string }) {
  const ask = useRedeployPrompt();
  return <button onClick={() => ask(what)}>ask</button>;
}

function AfterSave({ signature }: { signature: string }) {
  const afterSave = useRedeployAfterSave(signature, "Limits saved");
  return <button onClick={afterSave}>after save</button>;
}

const api = () => fakeResources({ services: { deploy: vi.fn().mockResolvedValue({ id: "d-s" }) }, applications: { redeploy: vi.fn().mockResolvedValue({ id: "d-a" }) } });

describe("RedeployPromptProvider", () => {
  it("does nothing outside a provider", async () => {
    render(<Ask />);
    await userEvent.setup().click(screen.getByRole("button", { name: "ask" }));
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("does nothing for a workload that never ran: its first deploy applies everything", async () => {
    render(
      <RedeployPromptProvider kind="applications" id="app-1" deployed={false} api={api()}>
        <Ask />
      </RedeployPromptProvider>,
    );
    await userEvent.setup().click(screen.getByRole("button", { name: "ask" }));
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });

  it("asks for an application and redeploys it with its own endpoint", async () => {
    const a = api();
    render(
      <RedeployPromptProvider kind="applications" id="app-1" deployed api={a}>
        <Ask what="Domain added" />
      </RedeployPromptProvider>,
    );
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "ask" }));
    const dialog = await screen.findByRole("dialog", { name: "Redeploy to apply" });
    expect(dialog).toHaveTextContent("Domain added, but not active yet");
    expect(dialog).not.toHaveTextContent("data in its volumes is kept");
    await user.click(screen.getByRole("button", { name: "Redeploy now" }));
    expect(a.applications.redeploy).toHaveBeenCalledWith("app-1");
    expect(navigateTo).toHaveBeenCalledWith("/deployments/d-a");
  });

  it("asks for a service, warns that connections drop and redeploys it with its own endpoint", async () => {
    const a = api();
    render(
      <RedeployPromptProvider kind="services" id="sv-1" deployed api={a}>
        <Ask />
      </RedeployPromptProvider>,
    );
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "ask" }));
    expect(await screen.findByRole("dialog", { name: "Redeploy to apply" })).toHaveTextContent("open connections are dropped");
    await user.click(screen.getByRole("button", { name: "Redeploy now" }));
    expect(a.services.deploy).toHaveBeenCalledWith("sv-1");
    expect(navigateTo).toHaveBeenCalledWith("/deployments/d-s");
  });

  it("follows a workload that has run since: the prompt starts working once it is deployed", async () => {
    const view = (deployed: boolean) => (
      <RedeployPromptProvider kind="applications" id="app-1" deployed={deployed} api={api()}>
        <Ask />
      </RedeployPromptProvider>
    );
    const { rerender } = render(view(false));
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: "ask" }));
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    rerender(view(true));
    await user.click(screen.getByRole("button", { name: "ask" }));
    expect(await screen.findByRole("dialog", { name: "Redeploy to apply" })).toBeInTheDocument();
  });
});

describe("useRedeployAfterSave", () => {
  it("asks only when what is saved differs from the last save", async () => {
    const view = (signature: string) => (
      <RedeployPromptProvider kind="applications" id="app-1" deployed api={api()}>
        <AfterSave signature={signature} />
      </RedeployPromptProvider>
    );
    const { rerender } = render(view("a"));
    const user = userEvent.setup();

    await user.click(screen.getByRole("button", { name: "after save" })); // nothing changed since the form opened
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();

    rerender(view("b"));
    await user.click(screen.getByRole("button", { name: "after save" }));
    expect(await screen.findByRole("dialog", { name: "Redeploy to apply" })).toHaveTextContent("Limits saved");
    await user.click(screen.getByRole("button", { name: "Later" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());

    await user.click(screen.getByRole("button", { name: "after save" })); // the same values again
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });
});
