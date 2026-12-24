import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import type { ResourcesApi } from "@/lib/resources/api";
import { SharedVariables } from "./shared-variables";

const setup = () => {
  const api = {
    sharedVariables: {
      list: vi.fn().mockResolvedValue({ items: [{ id: "v1", key: "REGION", value: "eu", reference: "{{project.REGION}}" }] }),
      create: vi.fn().mockResolvedValue({}),
      remove: vi.fn().mockResolvedValue(undefined),
    },
    secrets: { create: vi.fn().mockResolvedValue({ id: "s1" }) },
  };
  render(<SharedVariables api={api as unknown as ResourcesApi} scope={{ kind: "projects", id: "p1", name: "all environments", slug: "shop" }} />);
  return api;
};

describe("SharedVariables", () => {
  it("stores a name that looks like a credential as a secret of the scope", async () => {
    const api = setup();
    const user = userEvent.setup();
    expect(await screen.findByText("REGION")).toBeInTheDocument();
    await user.type(screen.getByLabelText("Name"), "DB_PASSWORD");
    await user.type(screen.getByLabelText("Value"), "hunter22");
    expect(screen.getByRole("switch", { name: "Store as a secret" })).toBeChecked();
    await user.click(screen.getByRole("button", { name: "Add variable" }));
    await waitFor(() => expect(api.sharedVariables.create).toHaveBeenCalledWith("projects", "p1", { key: "DB_PASSWORD", secretId: "s1" }));
    expect(api.secrets.create).toHaveBeenCalledWith({ name: "shop_DB_PASSWORD", value: "hunter22", projectId: "p1" });
  });

  it("adds a plain value and deletes a variable", async () => {
    const api = setup();
    const user = userEvent.setup();
    await user.type(screen.getByLabelText("Name"), "LOG_LEVEL");
    await user.type(screen.getByLabelText("Value"), "info");
    await user.click(screen.getByRole("button", { name: "Add variable" }));
    await waitFor(() => expect(api.sharedVariables.create).toHaveBeenCalledWith("projects", "p1", { key: "LOG_LEVEL", value: "info" }));
    await user.click(await screen.findByRole("button", { name: "Delete REGION" }));
    await waitFor(() => expect(api.sharedVariables.remove).toHaveBeenCalledWith("projects", "p1", "v1"));
  });
});
