import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { ResourcesApi } from "@/lib/resources/api";
import { ConnectGitHubDialog, GitHubAppStatus, isGitHubReturn } from "./github-app";

const credential = {
  id: "c1",
  name: "GitHub App x",
  gitHubApp: { appId: 1, slug: "x", installationId: null, account: null, installUrl: "https://github.com/apps/x/installations/new", webhookPath: "/webhooks/github-app/c1" },
};

describe("GitHub App", () => {
  afterEach(() => vi.restoreAllMocks());

  it("asks the API for a manifest and hands it to GitHub", async () => {
    const manifest = { url: "https://github.com/settings/apps/new?state=s", manifest: "{}", state: "s" };
    const startGitHubApp = vi.fn().mockResolvedValue(manifest);
    const submit = vi.fn();
    render(<ConnectGitHubDialog api={{ gitCredentials: { startGitHubApp } } as unknown as ResourcesApi} onClose={() => {}} submit={submit} />);
    await userEvent.type(screen.getByLabelText("GitHub organization"), "acme");
    await userEvent.click(screen.getByRole("button", { name: "Continue on GitHub" }));
    await waitFor(() => expect(submit).toHaveBeenCalledWith(manifest));
    expect(startGitHubApp).toHaveBeenCalledWith({ organization: "acme" });
  });

  it("offers to install an app that is not installed yet", async () => {
    const refreshInstallation = vi.fn().mockResolvedValue(credential);
    const onChanged = vi.fn();
    render(<GitHubAppStatus credential={credential as never} api={{ gitCredentials: { refreshInstallation } } as unknown as ResourcesApi} onChanged={onChanged} />);
    expect(screen.getByText("Not installed yet")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Install on GitHub" })).toHaveAttribute("href", credential.gitHubApp.installUrl);
    await userEvent.click(screen.getByRole("button", { name: "Check installation" }));
    await waitFor(() => expect(onChanged).toHaveBeenCalled());
  });

  it("recognises the ways GitHub sends the browser back", () => {
    expect(isGitHubReturn("?code=a&state=b")).toBe(true);
    expect(isGitHubReturn("?installation_id=7&setup_action=install")).toBe(true);
    expect(isGitHubReturn("?code=a")).toBe(false);
    expect(isGitHubReturn("")).toBe(false);
  });
});
