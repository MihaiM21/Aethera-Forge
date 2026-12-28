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
  volumes: [],
  scheduledTasks: 1,
  publishedPorts: [],
  importedId: null,
});

const service = (over: Record<string, unknown> = {}) => ({
  ...{ sourceId: "graf", name: "grafana", type: "grafana", project: "Turn One", environment: "production", images: ["grafana/grafana-oss"], domains: [], variables: 2, secrets: 1 },
  ...{ hiddenVariables: [], volumes: ["/var/lib/grafana"], scheduledTasks: 0, publishedPorts: [], warnings: [], unsupported: null, importedId: null },
  ...over,
});

const database = (over: Record<string, unknown> = {}) => ({
  ...{ sourceId: "pg", name: "main-db", type: "standalone-postgresql", project: "Turn One", environment: "production", templateKey: "postgres", image: "postgres:17-alpine" },
  ...{ volumes: ["/var/lib/postgresql/data"], publicPort: 5432, warnings: ["It is imported closed."], unsupported: null, importedId: null },
  ...over,
});

function setup() {
  const previewCoolify = vi.fn().mockResolvedValue({
    applications: [application("web"), application("pasted", "No repository behind it.")],
    services: [service()],
    databases: [database(), database({ sourceId: "old", name: "old-db", importedId: "s-old" })],
    truncated: false,
  });
  const fromCoolify = vi.fn().mockResolvedValue({
    results: [
      { sourceId: "web", name: "web", status: "created", kind: "application", applicationId: "a1", serviceId: null, message: null, warnings: [] },
      { sourceId: "pg", name: "main-db", status: "created", kind: "database", applicationId: null, serviceId: "s1", message: "Its volumes are empty.", warnings: [] },
    ],
  });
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
    expect(screen.getAllByText(/open to the internet on 5432 in Coolify/)).toHaveLength(2);
    expect(screen.getByRole("checkbox", { name: "old-db" })).toBeDisabled();
    expect(screen.getByRole("link", { name: "Already imported" })).toHaveAttribute("href", expect.stringContaining("/services/s-old"));
    expect(fromCoolify).not.toHaveBeenCalled();

    // Everything that can come over is chosen; what is not wanted is taken off.
    await userEvent.click(screen.getByRole("checkbox", { name: "grafana" }));
    await userEvent.click(screen.getByRole("button", { name: "Import 2 resources" }));
    await waitFor(() =>
      expect(fromCoolify).toHaveBeenCalledWith({
        url: "http://10.0.0.5:8000",
        token: "tok",
        serverId: "s1",
        applicationIds: ["web"],
        databaseIds: ["pg"],
        serviceIds: [],
        gitCredentialId: undefined,
        includeDomains: false,
        includePublishedPorts: false,
      }),
    );
    expect(await screen.findAllByText("created")).toHaveLength(2);
    expect(screen.getByRole("link", { name: "main-db" })).toHaveAttribute("href", expect.stringContaining("/services/s1"));
  });
});
