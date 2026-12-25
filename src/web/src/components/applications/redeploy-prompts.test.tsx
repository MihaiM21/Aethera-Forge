import * as React from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { RedeployPromptProvider } from "@/components/resources/redeploy-prompt";
import { fakeResources } from "@/test/resources-fixtures";
import type { Domain } from "@/lib/resources/types";
import { navigateTo } from "@/lib/navigate";
import { BuildTab, CustomLabelsEditor, HealthTab, ResourcesTab } from "./config-tabs";
import { DomainsTab } from "./domains-tab";
import { EnvTab } from "./env-tab";
import { StorageTab } from "./storage-tab";

vi.mock("@/lib/navigate", () => ({ navigateTo: vi.fn() }));

beforeEach(() => {
  vi.mocked(navigateTo).mockClear();
  vi.spyOn(window, "confirm").mockReturnValue(true);
});
afterEach(() => vi.restoreAllMocks());

/** The prompt each tab opens when something that only reaches the container on the next deployment was saved. */
const PROMPT = { name: "Redeploy to apply" };

function page(api: ReturnType<typeof fakeResources>, children: React.ReactNode) {
  return render(
    <RedeployPromptProvider kind="applications" id="app-1" deployed api={api}>
      {children}
    </RedeployPromptProvider>,
  );
}

const noDialog = () => expect(screen.queryByRole("dialog", PROMPT)).not.toBeInTheDocument();

// ------------------------------------------------------------------------------------------------ environment

const envVar = (over: Record<string, unknown> = {}) =>
  ({ id: "v1", workloadId: "app-1", key: "LOG_LEVEL", value: "info", isSecret: false, secretId: null, secretName: null, secretVersion: null, isBuildTime: true, isRuntime: true, isPreview: false, ...over }) as never;

describe("EnvTab", () => {
  function setup(items = [envVar()]) {
    const envVars = {
      list: vi.fn().mockResolvedValue({ items, nextCursor: null }),
      create: vi.fn().mockResolvedValue({}),
      update: vi.fn().mockResolvedValue({}),
      remove: vi.fn().mockResolvedValue(undefined),
      importDotenv: vi.fn().mockResolvedValue({}),
    };
    page(fakeResources({ envVars, applications: { redeploy: vi.fn().mockResolvedValue({ id: "d-9" }) } }), <EnvTab kind="applications" id="app-1" slug="web" api={fakeResources({ envVars })} />);
    return { envVars, user: userEvent.setup() };
  }

  it("imports a .env file with the sensitive names preselected as secrets, replacing existing ones", async () => {
    const { envVars, user } = setup();
    await user.click(await screen.findByRole("button", { name: /Import .env/ }));
    await user.type(await screen.findByLabelText(".env contents"), "DB_PASSWORD=x{Enter}PORT=80{Enter}FEATURE=on");
    expect(screen.getByRole("checkbox", { name: "DB_PASSWORD" })).toBeChecked();
    expect(screen.getByRole("checkbox", { name: "PORT" })).not.toBeChecked();
    await user.click(screen.getByRole("checkbox", { name: "FEATURE" }));
    await user.click(screen.getByRole("button", { name: "Import" }));
    await waitFor(() =>
      expect(envVars.importDotenv).toHaveBeenCalledWith("applications", "app-1", "DB_PASSWORD=x\nPORT=80\nFEATURE=on", {
        overwrite: true,
        secretKeys: ["DB_PASSWORD", "FEATURE"],
      }),
    );
  });

  it("asks after a variable was added", async () => {
    const { envVars, user } = setup();
    await user.click(await screen.findByRole("button", { name: /Add variable/ }));
    await user.type(await screen.findByLabelText("Name"), "NEW_KEY");
    await user.type(screen.getByLabelText("Value"), "1");
    await user.click(screen.getByRole("button", { name: "Save" }));
    await waitFor(() => expect(envVars.create).toHaveBeenCalled());
    expect(await screen.findByRole("dialog", PROMPT)).toHaveTextContent("Variable added, but not active yet");
  });

  it("asks after a variable's value was changed", async () => {
    const { envVars, user } = setup();
    await user.click(await screen.findByRole("button", { name: "Edit" }));
    await user.type(await screen.findByLabelText("Value"), "x");
    await user.click(screen.getByRole("button", { name: "Save" }));
    await waitFor(() => expect(envVars.update).toHaveBeenCalled());
    expect(await screen.findByRole("dialog", PROMPT)).toHaveTextContent("Variable saved, but not active yet");
  });

  it("does not ask when an edit changes nothing", async () => {
    const { envVars, user } = setup();
    await user.click(await screen.findByRole("button", { name: "Edit" }));
    await screen.findByLabelText("Value");
    await user.click(screen.getByRole("button", { name: "Save" }));
    await waitFor(() => expect(envVars.update).toHaveBeenCalled());
    await waitFor(() => expect(screen.queryByLabelText("Value")).not.toBeInTheDocument());
    noDialog();
  });

  it("asks after a variable was deleted", async () => {
    const { envVars, user } = setup();
    await user.click(await screen.findByRole("button", { name: "Delete LOG_LEVEL" }));
    await waitFor(() => expect(envVars.remove).toHaveBeenCalled());
    expect(await screen.findByRole("dialog", PROMPT)).toHaveTextContent("Variable deleted, but not active yet");
  });

  it("asks after a .env file was imported", async () => {
    const { envVars, user } = setup();
    await user.click(await screen.findByRole("button", { name: /Import \.env/ }));
    await user.type(await screen.findByLabelText(".env contents"), "A=1");
    await user.click(screen.getByRole("button", { name: "Import" }));
    await waitFor(() => expect(envVars.importDotenv).toHaveBeenCalled());
    expect(await screen.findByRole("dialog", PROMPT)).toHaveTextContent("Variables imported, but not active yet");
  });
});

// ------------------------------------------------------------------------------------------------ storage

describe("StorageTab", () => {
  const volume = { id: "vol-1", workloadId: "app-1", name: "data", mountPath: "/data", hostPath: null, readOnly: false, backupEnabled: false };
  function setup() {
    const volumes = { list: vi.fn().mockResolvedValue({ items: [volume], nextCursor: null }), create: vi.fn().mockResolvedValue({}), remove: vi.fn().mockResolvedValue(undefined) };
    page(fakeResources({ volumes, applications: { redeploy: vi.fn() } }), <StorageTab kind="applications" id="app-1" api={fakeResources({ volumes })} />);
    return { volumes, user: userEvent.setup() };
  }

  it("asks after a volume was added", async () => {
    const { volumes, user } = setup();
    await user.click(await screen.findByRole("button", { name: /Add volume/ }));
    const dialog = await screen.findByRole("dialog", { name: "Add volume" });
    await user.type(within(dialog).getByLabelText("Name"), "uploads");
    await user.type(within(dialog).getByLabelText("Mount path"), "/uploads");
    await user.click(within(dialog).getByRole("button", { name: "Add volume" }));
    await waitFor(() => expect(volumes.create).toHaveBeenCalled());
    expect(await screen.findByRole("dialog", PROMPT)).toHaveTextContent("Volume added, but not active yet");
  });

  it("asks after a volume was removed", async () => {
    const { volumes, user } = setup();
    await user.click(await screen.findByRole("button", { name: "Remove data" }));
    await waitFor(() => expect(volumes.remove).toHaveBeenCalledWith("vol-1"));
    expect(await screen.findByRole("dialog", PROMPT)).toHaveTextContent("Volume removed, but not active yet");
  });
});

// ------------------------------------------------------------------------------------------------ domains

describe("DomainsTab", () => {
  const domain = {
    id: "dom-1", workloadId: "app-1", serverId: "srv-1", hostname: "app.example.com", pathPrefix: "/", httpsEnabled: true, targetPort: null, isPrimary: true,
    composeService: null, redirectTo: null, stripPathPrefix: false, basicAuthUsers: [], dnsProviderId: null,
    certificate: { status: "none", expiresAt: null, error: null }, dns: { status: "unknown", checkedAt: null, resolvedIps: [] }, warnings: [],
    createdAt: "2026-10-01T00:00:00Z", updatedAt: "2026-10-01T00:00:00Z",
  } as unknown as Domain;
  function setup() {
    const domains = {
      list: vi.fn().mockResolvedValue({ items: [domain], nextCursor: null }),
      create: vi.fn().mockResolvedValue(domain),
      update: vi.fn().mockResolvedValue(domain),
      remove: vi.fn().mockResolvedValue(undefined),
      dnsProviders: vi.fn().mockResolvedValue([]),
      verifyDns: vi.fn(),
    };
    page(fakeResources({ domains, applications: { redeploy: vi.fn() } }), <DomainsTab kind="applications" id="app-1" api={fakeResources({ domains })} />);
    return { domains, user: userEvent.setup() };
  }

  it("asks after a domain was added", async () => {
    const { domains, user } = setup();
    await user.click(await screen.findByRole("button", { name: /Add domain/ }));
    const dialog = await screen.findByRole("dialog", { name: "Add domain" });
    await user.type(within(dialog).getByLabelText("Hostname"), "www.example.com");
    await user.click(within(dialog).getByRole("button", { name: "Add domain" }));
    await waitFor(() => expect(domains.create).toHaveBeenCalled());
    expect(await screen.findByRole("dialog", PROMPT)).toHaveTextContent("Domain added, but not active yet");
  });

  it("asks after a domain was changed", async () => {
    const { domains, user } = setup();
    await user.click(await screen.findByRole("button", { name: "Edit app.example.com" }));
    const dialog = await screen.findByRole("dialog", { name: "Edit domain" });
    await user.click(within(dialog).getByRole("button", { name: "Save" }));
    await waitFor(() => expect(domains.update).toHaveBeenCalled());
    expect(await screen.findByRole("dialog", PROMPT)).toHaveTextContent("Domain updated, but not active yet");
  });

  it("asks after a domain was removed", async () => {
    const { domains, user } = setup();
    await user.click(await screen.findByRole("button", { name: "Remove app.example.com" }));
    await waitFor(() => expect(domains.remove).toHaveBeenCalledWith("dom-1"));
    expect(await screen.findByRole("dialog", PROMPT)).toHaveTextContent("Domain removed, but not active yet");
  });
});

// ------------------------------------------------------------------------------------------------ resources, health, image, labels

const app = (over: Record<string, unknown> = {}) =>
  ({
    id: "app-1",
    serverId: "srv-1",
    sourceKind: "dockerImage",
    customLabels: {},
    image: { image: "postgres", tag: "16", pullPolicy: "always" },
    build: null,
    gitSource: null,
    compose: null,
    buildServerId: null,
    runtime: { ports: [], priority: "normal", strategy: "recreate", restartPolicy: "unlessStopped", resources: {}, healthCheck: { type: "none" } },
    ...over,
  }) as never;

describe("ResourcesTab", () => {
  const servers = { capacity: vi.fn().mockResolvedValue([]) } as never;
  function setup() {
    const update = vi.fn().mockResolvedValue({});
    const api = fakeResources({ applications: { update, redeploy: vi.fn() } });
    page(api, <ResourcesTab app={app()} api={api} servers={servers} onSaved={() => {}} />);
    return { update, user: userEvent.setup() };
  }

  it("asks after a limit was changed", async () => {
    const { update, user } = setup();
    await user.type(screen.getByLabelText("CPU limit (cores)"), "1.5");
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    await waitFor(() => expect(update).toHaveBeenCalled());
    expect(await screen.findByRole("dialog", PROMPT)).toHaveTextContent("Resource settings saved, but not active yet");
  });

  it("does not ask when nothing changed", async () => {
    const { update, user } = setup();
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    await waitFor(() => expect(update).toHaveBeenCalled());
    noDialog();
  });
});

describe("HealthTab", () => {
  it("asks after the health check was changed", async () => {
    const update = vi.fn().mockResolvedValue({});
    const api = fakeResources({ applications: { update, redeploy: vi.fn() } });
    page(api, <HealthTab app={app()} api={api} onSaved={() => {}} />);
    const user = userEvent.setup();
    await user.selectOptions(screen.getByLabelText("Type"), "tcp");
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    await waitFor(() => expect(update).toHaveBeenCalled());
    expect(await screen.findByRole("dialog", PROMPT)).toHaveTextContent("Health check saved, but not active yet");
  });
});

describe("BuildTab for an image application", () => {
  it("asks after the tag was changed, and not for a save that changes nothing", async () => {
    const update = vi.fn().mockResolvedValue({});
    const api = fakeResources({ applications: { update, redeploy: vi.fn() } });
    page(api, <BuildTab app={app()} api={api} onSaved={() => {}} />);
    const user = userEvent.setup();

    await user.click(screen.getByRole("button", { name: "Save changes" }));
    await waitFor(() => expect(update).toHaveBeenCalledTimes(1));
    noDialog();

    await user.clear(screen.getByLabelText("Tag"));
    await user.type(screen.getByLabelText("Tag"), "17");
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    expect(await screen.findByRole("dialog", PROMPT)).toHaveTextContent("Image settings saved, but not active yet");
  });
});

describe("CustomLabelsEditor", () => {
  it("asks after a label was added", async () => {
    const update = vi.fn().mockResolvedValue({});
    const api = fakeResources({ applications: { update, redeploy: vi.fn() } });
    page(api, <CustomLabelsEditor app={app()} api={api} onSaved={() => {}} />);
    const user = userEvent.setup();
    await user.click(screen.getByRole("button", { name: /Add label/ }));
    await user.type(screen.getByLabelText("Label name"), "traefik.http.middlewares.x.compress");
    await user.type(screen.getByLabelText("Label value"), "true");
    await user.click(screen.getByRole("button", { name: "Save changes" }));
    await waitFor(() => expect(update).toHaveBeenCalled());
    expect(await screen.findByRole("dialog", PROMPT)).toHaveTextContent("Labels saved, but not active yet");
  });
});
