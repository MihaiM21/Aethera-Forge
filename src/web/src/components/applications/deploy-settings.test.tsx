import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import type { ResourcesApi } from "@/lib/resources/api";
import type { Application } from "@/lib/resources/types";
import { DeploySettingsForm } from "./deploy-settings";

const app = (extra: Partial<Application> = {}) =>
  ({
    id: "app-1",
    sourceKind: "git",
    gitSource: { repositoryUrl: "https://github.com/a/b.git" },
    deploy: { preDeployCommand: null, postDeployCommand: "npm run migrate", service: null, watchPaths: ["apps/web/**"] },
    ...extra,
  }) as unknown as Application;

const setup = (value: Application) => {
  const update = vi.fn().mockResolvedValue({});
  render(<DeploySettingsForm app={value} api={{ applications: { update } } as unknown as ResourcesApi} onSaved={() => {}} />);
  return update;
};

describe("DeploySettingsForm", () => {
  it("saves the commands and one watch path per line", async () => {
    const update = setup(app());
    const user = userEvent.setup();
    await user.type(screen.getByLabelText("Before deployment"), "./backup.sh");
    await user.type(screen.getByLabelText("Watch paths"), "{enter}package.json{enter}");
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    await waitFor(() =>
      expect(update).toHaveBeenCalledWith("app-1", {
        deploy: { preDeployCommand: "./backup.sh", postDeployCommand: "npm run migrate", watchPaths: ["apps/web/**", "package.json"] },
      }),
    );
  });

  it("asks for a service only for compose, and for watch paths only with a repository", async () => {
    const update = setup(app({ sourceKind: "compose", gitSource: null }));
    const user = userEvent.setup();
    expect(screen.queryByLabelText("Watch paths")).not.toBeInTheDocument();
    await user.type(screen.getByLabelText("Compose service"), "web");
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    await waitFor(() => expect(update).toHaveBeenCalledWith("app-1", { deploy: { preDeployCommand: "", postDeployCommand: "npm run migrate", service: "web" } }));
  });
});
