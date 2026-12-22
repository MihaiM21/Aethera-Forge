import * as React from "react";
import { describe, expect, it, vi, beforeEach } from "vitest";
import { render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import {
  AppLinks,
  buildAppLinks,
  formatHostForUrl,
  hasPublicHttpPublishedPort,
  resolveServerHost,
  type AppLinkDomain,
  type AppLinkPort,
} from "./app-links";

const copyText = vi.fn().mockResolvedValue(true);
vi.mock("@/components/servers/common", () => ({
  copyText: (...args: unknown[]) => copyText(...args),
}));

function makeDomain(over: Partial<AppLinkDomain> = {}): AppLinkDomain {
  return {
    id: "d-1",
    hostname: "app.example.com",
    pathPrefix: "/",
    httpsEnabled: true,
    isPrimary: false,
    isAutomatic: false,
    redirectTo: null,
    ...over,
  };
}

function makePort(over: Partial<AppLinkPort> = {}): AppLinkPort {
  return {
    id: "p-1",
    publishedPort: 8080,
    isHttp: true,
    bindScope: "public",
    ...over,
  };
}

describe("app-links helpers", () => {
  it("formats IPv4, hostnames, raw IPv6, and bracketed IPv6 hosts", () => {
    expect(formatHostForUrl("203.0.113.10")).toBe("203.0.113.10");
    expect(formatHostForUrl(" srv.example.com ")).toBe("srv.example.com");
    expect(formatHostForUrl("2001:db8::1")).toBe("[2001:db8::1]");
    expect(formatHostForUrl("[2001:db8::1]")).toBe("[2001:db8::1]");
    expect(formatHostForUrl("   ")).toBe("");
  });

  it("resolves publicIp before host", () => {
    expect(resolveServerHost({ publicIp: "203.0.113.5", host: "10.0.0.5" })).toBe("203.0.113.5");
    expect(resolveServerHost({ publicIp: "  ", host: "srv.local" })).toBe("srv.local");
    expect(resolveServerHost({ publicIp: null, host: null })).toBeNull();
    expect(resolveServerHost(undefined)).toBeNull();
  });

  it("orders domains with primary first, non-wildcard before wildcard, then public HTTP ports", () => {
    const domains = [
      makeDomain({ id: "wild", hostname: "*.example.com", isPrimary: false }),
      makeDomain({ id: "sec", hostname: "second.example.com", pathPrefix: "/api", httpsEnabled: false, isAutomatic: true }),
      makeDomain({ id: "prim", hostname: "primary.example.com", isPrimary: true, redirectTo: "apex.example.com" }),
      makeDomain({ id: "third", hostname: "third.example.com" }),
    ];
    const ports = [
      makePort({ id: "pub", publishedPort: 8080, isHttp: true, bindScope: "public" }),
      makePort({ id: "str", publishedPort: "9090", isHttp: true }),
      makePort({ id: "priv", publishedPort: 3000, isHttp: true, bindScope: "private" }),
      makePort({ id: "loop", publishedPort: 4000, isHttp: true, bindScope: "loopback" }),
      makePort({ id: "tcp", publishedPort: 5432, isHttp: false, bindScope: "public" }),
      makePort({ id: "unpub", publishedPort: null, isHttp: true, bindScope: "public" }),
    ];

    const links = buildAppLinks(domains, ports, "203.0.113.10");
    expect(links.map((l) => [l.kind, l.href, l.label])).toEqual([
      ["domain", "https://primary.example.com", "primary.example.com"],
      ["domain", "http://second.example.com/api", "second.example.com/api"],
      ["domain", "https://third.example.com", "third.example.com"],
      ["domain", null, "*.example.com"],
      ["port", "http://203.0.113.10:8080", "203.0.113.10:8080"],
      ["port", "http://203.0.113.10:9090", "203.0.113.10:9090"],
    ]);
    expect(links[0]).toMatchObject({ isPrimary: true, redirectTo: "apex.example.com" });
    expect(links[1]).toMatchObject({ isAutomatic: true, httpsEnabled: false });
    expect(links[4]).toMatchObject({ port: 8080 });
    expect(links[5]).toMatchObject({ port: 9090 });
  });

  it("brackets IPv6 server hosts for published HTTP ports", () => {
    const links = buildAppLinks([], [makePort({ publishedPort: 3000 })], "2001:db8::42");
    expect(links).toEqual([
      {
        id: "port-p-1",
        kind: "port",
        href: "http://[2001:db8::42]:3000",
        label: "[2001:db8::42]:3000",
        port: 3000,
      },
    ]);
  });

  it("detects whether any port is a public HTTP published port", () => {
    expect(hasPublicHttpPublishedPort([makePort({ bindScope: "private" })])).toBe(false);
    expect(hasPublicHttpPublishedPort([makePort({ bindScope: "loopback" })])).toBe(false);
    expect(hasPublicHttpPublishedPort([makePort({ isHttp: false })])).toBe(false);
    expect(hasPublicHttpPublishedPort([makePort({ publishedPort: null })])).toBe(false);
    expect(hasPublicHttpPublishedPort([makePort({ publishedPort: 0 })])).toBe(false);
    expect(hasPublicHttpPublishedPort([makePort({ publishedPort: -1 })])).toBe(false);
    expect(hasPublicHttpPublishedPort([makePort({ publishedPort: 65536 })])).toBe(false);
    expect(hasPublicHttpPublishedPort([makePort({ publishedPort: 8080.5 })])).toBe(false);
    expect(hasPublicHttpPublishedPort([makePort({ publishedPort: "8080.5" })])).toBe(false);
    expect(hasPublicHttpPublishedPort([makePort({ publishedPort: 8080, protocol: "udp" })])).toBe(false);
    expect(hasPublicHttpPublishedPort([makePort({ publishedPort: 8080, protocol: "tcp", isHttp: true, bindScope: "public" })])).toBe(true);
    expect(hasPublicHttpPublishedPort([makePort({ publishedPort: "8081", isHttp: true, bindScope: undefined })])).toBe(true);
  });

  it("rejects out-of-range, fractional, and UDP ports and deduplicates matching URLs", () => {
    const domains = [makeDomain({ id: "d-ip", hostname: "203.0.113.10:8080", httpsEnabled: false })];
    const ports = [
      makePort({ id: "zero", publishedPort: 0 }),
      makePort({ id: "neg", publishedPort: -1 }),
      makePort({ id: "high", publishedPort: 65536 }),
      makePort({ id: "frac", publishedPort: 8080.5 }),
      makePort({ id: "udp", publishedPort: 8080, protocol: "udp" }),
      makePort({ id: "dup-dom", publishedPort: 8080, protocol: "tcp" }),
      makePort({ id: "ok-1", publishedPort: 9000, protocol: "tcp" }),
      makePort({ id: "ok-2", publishedPort: 9000, protocol: "tcp" }),
    ];

    const links = buildAppLinks(domains, ports, "203.0.113.10");
    expect(links.map((l) => [l.kind, l.href])).toEqual([
      ["domain", "http://203.0.113.10:8080"],
      ["port", "http://203.0.113.10:9000"],
    ]);
  });
});

describe("AppLinks", () => {
  beforeEach(() => {
    copyText.mockReset();
    copyText.mockResolvedValue(true);
  });

  it("renders a single domain as a direct external link with a copy button and no dropdown", async () => {
    const user = userEvent.setup();
    render(
      <AppLinks
        domains={[makeDomain({ hostname: "app.example.com", pathPrefix: "/app", isPrimary: true })]}
        domainsLoading={false}
        domainsError={null}
        portLinks={[]}
        onManageDomains={vi.fn()}
      />,
    );

    const anchor = screen.getByRole("link", { name: "https://app.example.com/app" });
    expect(anchor).toHaveAttribute("href", "https://app.example.com/app");
    expect(anchor).toHaveAttribute("target", "_blank");
    expect(anchor).toHaveAttribute("rel", "noreferrer");
    expect(screen.queryByRole("button", { name: /Links/ })).not.toBeInTheDocument();

    await user.click(screen.getByRole("button", { name: "Copy https://app.example.com/app" }));
    expect(copyText).toHaveBeenCalledWith("https://app.example.com/app");
    expect(screen.getByText("Copied https://app.example.com/app")).toHaveAttribute("aria-live", "polite");
  });

  it("announces clipboard failures in the polite live region", async () => {
    copyText.mockResolvedValueOnce(false);
    const user = userEvent.setup();
    render(
      <AppLinks
        domains={[makeDomain({ hostname: "app.example.com", isPrimary: true })]}
        domainsLoading={false}
        domainsError={null}
        portLinks={[]}
        onManageDomains={vi.fn()}
      />,
    );

    await user.click(screen.getByRole("button", { name: "Copy https://app.example.com" }));
    expect(copyText).toHaveBeenCalledWith("https://app.example.com");
    expect(screen.getByText("Could not copy URL")).toHaveAttribute("aria-live", "polite");
  });

  it("sorts primary first even when later in the API array and lists all domains with badges in the dropdown", async () => {
    const user = userEvent.setup();
    const onManageDomains = vi.fn();
    render(
      <AppLinks
        domains={[
          makeDomain({ id: "d-auto", hostname: "auto.example.com", isAutomatic: true, httpsEnabled: false }),
          makeDomain({ id: "d-prim", hostname: "main.example.com", isPrimary: true, redirectTo: "target.example.com" }),
        ]}
        domainsLoading={false}
        domainsError={null}
        portLinks={[]}
        onManageDomains={onManageDomains}
      />,
    );

    expect(screen.getByRole("link", { name: "https://main.example.com" })).toHaveAttribute(
      "href",
      "https://main.example.com",
    );

    await user.click(screen.getByRole("button", { name: /Links\s*2/ }));
    const menu = await screen.findByRole("menu");
    expect(within(menu).getAllByRole("group")).toHaveLength(2);
    expect(
      within(menu).getByRole("menuitem", { name: "main.example.com, primary, redirects to target.example.com" }),
    ).toBeInTheDocument();
    expect(
      within(menu).getByRole("menuitem", { name: "auto.example.com, auto, http only" }),
    ).toBeInTheDocument();
    expect(within(menu).getByText("primary")).toBeInTheDocument();
    const redirectBadge = within(menu).getByText("→ target.example.com");
    expect(redirectBadge).toBeInTheDocument();
    expect(redirectBadge).toHaveClass("max-w-full", "truncate");
    expect(within(menu).getByText("auto")).toBeInTheDocument();
    expect(within(menu).getByText("http only")).toBeInTheDocument();

    const copyRow = within(menu).getByRole("menuitem", { name: "Copy http://auto.example.com" });
    await user.click(copyRow);
    expect(copyText).toHaveBeenCalledWith("http://auto.example.com");

    await user.click(within(menu).getByRole("menuitem", { name: "Manage domains" }));
    expect(onManageDomains).toHaveBeenCalledTimes(1);
  });

  it("uses the legacy execCommand copy fallback inside the open Links menu when navigator.clipboard is unavailable", async () => {
    const { copyText: realCopyText } = await vi.importActual<typeof import("@/components/servers/common")>(
      "@/components/servers/common",
    );
    copyText.mockImplementationOnce(realCopyText);

    const prevClipboard = Object.getOwnPropertyDescriptor(navigator, "clipboard");
    const prevExecCommand = Object.getOwnPropertyDescriptor(document, "execCommand");
    let host: Element | null = null;
    let selected = "";
    const execCommand = vi.fn((command: string) => {
      if (command !== "copy") return false;
      const ta = document.activeElement as HTMLTextAreaElement | null;
      host = ta?.closest('[role="menu"]') ?? null;
      selected = ta ? ta.value.slice(ta.selectionStart, ta.selectionEnd) : "";
      return true;
    });
    Object.defineProperty(document, "execCommand", { value: execCommand, configurable: true });

    try {
      const user = userEvent.setup();
      // userEvent.setup() installs its own clipboard stub; hide it so copyText takes the legacy path.
      Object.defineProperty(navigator, "clipboard", { value: undefined, configurable: true });

      render(
        <AppLinks
          domains={[
            makeDomain({ id: "d-auto", hostname: "auto.example.com", isAutomatic: true, httpsEnabled: false }),
            makeDomain({ id: "d-prim", hostname: "main.example.com", isPrimary: true }),
          ]}
          domainsLoading={false}
          domainsError={null}
          portLinks={[]}
          onManageDomains={vi.fn()}
        />,
      );

      await user.click(screen.getByRole("button", { name: /Links\s*2/ }));
      const menu = await screen.findByRole("menu");
      await user.click(within(menu).getByRole("menuitem", { name: "Copy http://auto.example.com" }));

      expect(await screen.findByText("Copied http://auto.example.com")).toHaveAttribute("aria-live", "polite");
      expect(execCommand).toHaveBeenCalledWith("copy");
      expect(host).toBe(menu);
      expect(selected).toBe("http://auto.example.com");
      expect(menu.querySelector("textarea")).toBeNull();
    } finally {
      if (prevClipboard) Object.defineProperty(navigator, "clipboard", prevClipboard);
      else Reflect.deleteProperty(navigator, "clipboard");
      if (prevExecCommand) Object.defineProperty(document, "execCommand", prevExecCommand);
      else Reflect.deleteProperty(document, "execCommand");
    }
  });

  it("renders a wildcard domain as static text with its badges rather than an anchor", () => {
    render(
      <AppLinks
        domains={[makeDomain({ hostname: "*.example.com", isPrimary: true, isAutomatic: true, httpsEnabled: false })]}
        domainsLoading={false}
        domainsError={null}
        portLinks={[]}
        onManageDomains={vi.fn()}
      />,
    );

    expect(screen.getByText("*.example.com")).toBeInTheDocument();
    expect(screen.getByText("primary")).toBeInTheDocument();
    expect(screen.getByText("auto")).toBeInTheDocument();
    expect(screen.getByText("http only")).toBeInTheDocument();
    expect(screen.queryByRole("link")).not.toBeInTheDocument();
  });

  it("does not open a Links dropdown when duplicate port URLs collapse to one link", () => {
    const portLinks = [
      { id: "port-1", kind: "port" as const, href: "http://203.0.113.10:8080", label: "203.0.113.10:8080", port: 8080 },
      { id: "port-2", kind: "port" as const, href: "http://203.0.113.10:8080", label: "203.0.113.10:8080", port: 8080 },
    ];
    render(
      <AppLinks
        domains={[]}
        domainsLoading={false}
        domainsError={null}
        portLinks={portLinks}
        onManageDomains={vi.fn()}
      />,
    );

    expect(screen.getByRole("link", { name: "http://203.0.113.10:8080" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /Links/ })).not.toBeInTheDocument();
  });

  it("renders a published public HTTP port link directly when no domain exists", () => {
    const portLinks = buildAppLinks([], [makePort({ publishedPort: 8080 })], "203.0.113.10");
    render(
      <AppLinks
        domains={[]}
        domainsLoading={false}
        domainsError={null}
        portLinks={portLinks}
        onManageDomains={vi.fn()}
      />,
    );

    const anchor = screen.getByRole("link", { name: "http://203.0.113.10:8080" });
    expect(anchor).toHaveAttribute("href", "http://203.0.113.10:8080");
    expect(screen.queryByText(/No link yet/)).not.toBeInTheDocument();
  });

  it("shows the domain as primary and lists the published port in the Links dropdown when both exist", async () => {
    const user = userEvent.setup();
    const portLinks = buildAppLinks([], [makePort({ publishedPort: 8080 })], "2001:db8::1");
    render(
      <AppLinks
        domains={[makeDomain({ hostname: "app.example.com", isPrimary: true })]}
        domainsLoading={false}
        domainsError={null}
        portLinks={portLinks}
        onManageDomains={vi.fn()}
      />,
    );

    expect(screen.getByRole("link", { name: "https://app.example.com" })).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: /Links\s*2/ }));
    const menu = await screen.findByRole("menu");
    expect(within(menu).getByRole("menuitem", { name: "[2001:db8::1]:8080, port 8080" })).toHaveAttribute(
      "href",
      "http://[2001:db8::1]:8080",
    );
    expect(within(menu).getByText("port 8080")).toBeInTheDocument();
  });

  it("excludes private, loopback, and non-HTTP ports from rendered links", () => {
    const portLinks = buildAppLinks(
      [],
      [
        makePort({ id: "p1", publishedPort: 8080, isHttp: true, bindScope: "private" }),
        makePort({ id: "p2", publishedPort: 8081, isHttp: true, bindScope: "loopback" }),
        makePort({ id: "p3", publishedPort: 5432, isHttp: false, bindScope: "public" }),
      ],
      "203.0.113.10",
    );
    render(
      <AppLinks
        domains={[]}
        domainsLoading={false}
        domainsError={null}
        portLinks={portLinks}
        onManageDomains={vi.fn()}
      />,
    );

    expect(screen.queryByRole("link")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: /No link yet/ })).toBeInTheDocument();
  });

  it("shows wildcard rows as disabled inside the dropdown when paired with a clickable link", async () => {
    const user = userEvent.setup();
    render(
      <AppLinks
        domains={[
          makeDomain({ id: "wild", hostname: "*.example.com", isPrimary: true }),
          makeDomain({ id: "real", hostname: "app.example.com", isPrimary: false }),
        ]}
        domainsLoading={false}
        domainsError={null}
        portLinks={[]}
        onManageDomains={vi.fn()}
      />,
    );

    expect(screen.getByRole("link", { name: "https://app.example.com" })).toBeInTheDocument();
    await user.click(screen.getByRole("button", { name: /Links\s*2/ }));
    const menu = await screen.findByRole("menu");
    const wildItem = within(menu).getByRole("menuitem", { name: /\*\.example\.com/ });
    expect(wildItem).toHaveAttribute("aria-disabled", "true");
    expect(wildItem.tagName).not.toBe("A");
  });

  it("renders nothing while loading with no links yet", () => {
    const { container } = render(
      <AppLinks
        domains={undefined}
        domainsLoading
        domainsError={null}
        portLinks={[]}
        onManageDomains={vi.fn()}
      />,
    );
    expect(container).toBeEmptyDOMElement();
  });

  it("renders nothing on fetch error with no data instead of claiming there are no links", () => {
    const { container } = render(
      <AppLinks
        domains={undefined}
        domainsLoading={false}
        domainsError={new Error("network down")}
        portLinks={[]}
        onManageDomains={vi.fn()}
      />,
    );
    expect(container).toBeEmptyDOMElement();
  });

  it("renders nothing while loading port server host or on port lookup error with no links", () => {
    const { container, rerender } = render(
      <AppLinks
        domains={[]}
        domainsLoading={false}
        domainsError={null}
        portLinks={[]}
        portsLoading
        portsError={null}
        onManageDomains={vi.fn()}
      />,
    );
    expect(container).toBeEmptyDOMElement();

    rerender(
      <AppLinks
        domains={[]}
        domainsLoading={false}
        domainsError={null}
        portLinks={[]}
        portsLoading={false}
        portsError={new Error("server lookup failed")}
        onManageDomains={vi.fn()}
      />,
    );
    expect(container).toBeEmptyDOMElement();
  });

  it("renders Add domain button when loaded cleanly with zero links and invokes onManageDomains", async () => {
    const user = userEvent.setup();
    const onManageDomains = vi.fn();
    render(
      <AppLinks
        domains={[]}
        domainsLoading={false}
        domainsError={null}
        portLinks={[]}
        onManageDomains={onManageDomains}
      />,
    );

    const add = screen.getByRole("button", { name: /No link yet · Add domain/ });
    await user.click(add);
    expect(onManageDomains).toHaveBeenCalledTimes(1);
  });
});
