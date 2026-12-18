import * as React from "react";
import { describe, expect, it, vi } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { RedeployPromptProvider } from "@/components/resources/redeploy-prompt";
import { fakeResources } from "@/test/resources-fixtures";
import { ServiceSettings } from "./service-detail-view";

vi.mock("@/lib/navigate", () => ({ navigateTo: vi.fn() }));
vi.mock("@/components/applications/move-panel", () => ({ MovePanel: () => null }));

const service = {
  id: "sv-1",
  name: "db",
  slug: "db",
  serverId: "srv-1",
  image: "postgres:17",
  templateVersion: "17",
  runtime: { ports: [] },
} as never;

const template = {
  key: "postgres",
  versions: [
    { version: "17", image: "postgres:17", isDefault: true },
    { version: "16", image: "postgres:16", isDefault: false },
  ],
} as never;

function setup() {
  const update = vi.fn().mockResolvedValue({});
  const api = fakeResources({ services: { update, deploy: vi.fn() } });
  render(
    <RedeployPromptProvider kind="services" id="sv-1" deployed api={api}>
      <ServiceSettings service={service} template={template} api={api} onSaved={() => {}} />
    </RedeployPromptProvider>,
  );
  return { update, user: userEvent.setup() };
}

describe("ServiceSettings", () => {
  it("asks to redeploy after another version was saved: the running container keeps its image", async () => {
    const { update, user } = setup();
    await user.selectOptions(screen.getByLabelText("Version"), "16");
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    await waitFor(() => expect(update).toHaveBeenCalledWith("sv-1", { name: "db", image: "postgres:16", templateVersion: "16" }));
    expect(await screen.findByRole("dialog", { name: "Redeploy to apply" })).toHaveTextContent("Version saved, but not active yet");
  });

  it("does not ask after a rename, which changes nothing on the container", async () => {
    const { update, user } = setup();
    await user.type(screen.getByLabelText("Name"), "2");
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    await waitFor(() => expect(update).toHaveBeenCalledWith("sv-1", { name: "db2" }));
    expect(screen.queryByRole("dialog", { name: "Redeploy to apply" })).not.toBeInTheDocument();
  });
});
