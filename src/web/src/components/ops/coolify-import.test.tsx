import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { describe, expect, it, vi } from "vitest";
import type { ResourcesApi } from "@/lib/resources/api";
import type { ServersApi } from "@/lib/servers/api";
import { CoolifyImportTab } from "./coolify-import";

const application = (sourceId: string, unsupported: string | null = null) => ({
  sourceId,
  name: sourceId,
  project: "Turn One",
  environment: "production",
  sourceKind: "nixpacks",
  repository: "https://github.com/acme/web",
  branch: "main",
  image: null,
  domains: [],
  variables: 3,
  secrets: 2,
  hiddenVariables: sourceId === "web" ? ["HIDDEN"] : [],
  warnings: [],
  unsupported,
});

function setup() {
  const previewCoolify = vi.fn().mockResolvedValue({
    applications: [application("web"), application("pasted", "No repository behind it.")],
    services: [{ name: "minio", type: "minio", project: "Turn One", environment: "production" }],
    databases: [],
    truncated: false,
  });
  const fromCoolify = vi.fn().mockResolvedValue({ results: [{ sourceId: "web", name: "web", status: "created", applicationId: "a1", message: null, warnings: [] }] });
  const api = { imports: { previewCoolify, fromCoolify }, gitCredentials: { list: vi.fn().mockResolvedValue({ items: [] }) } } as unknown as ResourcesApi;
  const servers = { list: vi.fn().mockResolvedValue({ items: [{ id: "s1", name: "main" }] }) } as unknown as ServersApi;
  render(<CoolifyImportTab api={api} servers={servers} />);
  return { previewCoolify, fromCoolify };
}

describe("Coolify import", () => {
  it("looks first, then imports only what can be imported", async () => {
    const { previewCoolify, fromCoolify } = setup();
    await userEvent.type(screen.getByLabelText("Coolify address"), "http://10.0.0.5:8000");
    await userEvent.type(screen.getByLabelText("API token"), "tok");
    expect(screen.getByText(/travel unencrypted/)).toBeInTheDocument();
    await userEvent.click(screen.getByRole("button", { name: "Look at Coolify" }));

    expect(await screen.findByText("No repository behind it.")).toBeInTheDocument();
    expect(previewCoolify).toHaveBeenCalledWith({ url: "http://10.0.0.5:8000", token: "tok" });
    expect(screen.getByRole("checkbox", { name: "pasted" })).toBeDisabled();
    expect(screen.getByText(/Set by hand/)).toHaveTextContent("HIDDEN");
    expect(screen.getByText(/minio · minio/)).toBeInTheDocument();
    expect(fromCoolify).not.toHaveBeenCalled();

    await userEvent.click(screen.getByRole("button", { name: "Import 1 application" }));
    await waitFor(() =>
      expect(fromCoolify).toHaveBeenCalledWith({
        url: "http://10.0.0.5:8000",
        token: "tok",
        serverId: "s1",
        applicationIds: ["web"],
        gitCredentialId: undefined,
        includeDomains: false,
      }),
    );
    expect(await screen.findByText("created")).toBeInTheDocument();
  });
});
