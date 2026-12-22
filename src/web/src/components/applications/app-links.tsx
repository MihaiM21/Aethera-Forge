"use client";

import * as React from "react";
import {
  CheckIcon,
  ChevronDownIcon,
  CopyIcon,
  ExternalLinkIcon,
  GlobeIcon,
  Link2Icon,
} from "lucide-react";
import { copyText } from "@/components/servers/common";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuGroup,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu";
import type { Application, Domain } from "@/lib/resources/types";
import { toNum } from "@/lib/servers/format";

export type AppLinkDomain = Pick<
  Domain,
  "id" | "hostname" | "pathPrefix" | "httpsEnabled" | "isPrimary" | "isAutomatic" | "redirectTo"
>;

export type AppLinkPort = Pick<
  Application["runtime"]["ports"][number],
  "publishedPort" | "isHttp" | "bindScope"
> & { id?: string; protocol?: string };

export type AppLink = {
  id: string;
  kind: "domain" | "port";
  href: string | null;
  label: string;
  isPrimary?: boolean;
  isAutomatic?: boolean;
  redirectTo?: string | null;
  httpsEnabled?: boolean;
  port?: number;
};

/** Resolve the externally reachable host string from a server record. */
export function resolveServerHost(
  server?: { publicIp?: string | null; host?: string | null } | null,
): string | null {
  return server?.publicIp?.trim() || server?.host?.trim() || null;
}

/** Bracket raw IPv6 literals so `http://[addr]:port` parses as a valid URL. */
export function formatHostForUrl(host: string): string {
  const trimmed = host.trim();
  if (!trimmed) return "";
  if (trimmed.includes(":") && !(trimmed.startsWith("[") && trimmed.endsWith("]"))) {
    return `[${trimmed}]`;
  }
  return trimmed;
}

function isPublicHttpPublishedPort(port: AppLinkPort): boolean {
  const num = toNum(port.publishedPort);
  return (
    num !== null &&
    Number.isInteger(num) &&
    num >= 1 &&
    num <= 65535 &&
    port.isHttp &&
    (port.protocol ?? "tcp") === "tcp" &&
    (port.bindScope ?? "public") === "public"
  );
}

function dedupePortLinks(
  domainLinks: ReadonlyArray<AppLink>,
  portLinks: ReadonlyArray<AppLink>,
): AppLink[] {
  const seen = new Set<string>();
  for (const d of domainLinks) {
    if (d.href) seen.add(d.href);
  }
  const unique: AppLink[] = [];
  for (const p of portLinks) {
    if (p.href) {
      if (seen.has(p.href)) continue;
      seen.add(p.href);
    }
    unique.push(p);
  }
  return unique;
}

function linkAccessibleName(link: AppLink): string {
  const parts: string[] = [link.label];
  if (link.isPrimary) parts.push("primary");
  if (link.isAutomatic) parts.push("auto");
  if (link.redirectTo) parts.push(`redirects to ${link.redirectTo}`);
  if (link.kind === "domain" && link.httpsEnabled === false) parts.push("http only");
  if (link.kind === "port" && link.port != null) parts.push(`port ${link.port}`);
  return parts.join(", ");
}

/** True when at least one port is publicly published and marked HTTP. */
export function hasPublicHttpPublishedPort(ports: ReadonlyArray<AppLinkPort>): boolean {
  return ports.some(isPublicHttpPublishedPort);
}

/**
 * Produce ordered application links:
 * 1. Domains: primary first, then non-wildcard before wildcard, preserving input order otherwise.
 * 2. Public HTTP published ports: only when `serverHost` is known.
 */
export function buildAppLinks(
  domains: ReadonlyArray<AppLinkDomain>,
  ports: ReadonlyArray<AppLinkPort>,
  serverHost?: string | null,
): AppLink[] {
  const sortedDomains = [...domains].sort((a, b) => {
    if (a.isPrimary !== b.isPrimary) return a.isPrimary ? -1 : 1;
    const aWild = a.hostname.startsWith("*.");
    const bWild = b.hostname.startsWith("*.");
    if (aWild !== bWild) return aWild ? 1 : -1;
    return 0;
  });

  const domainLinks: AppLink[] = sortedDomains.map((d) => {
    const prefix = d.pathPrefix === "/" ? "" : d.pathPrefix;
    const isWild = d.hostname.startsWith("*.");
    const label = `${d.hostname}${prefix}`;
    const href = isWild ? null : `${d.httpsEnabled ? "https" : "http"}://${label}`;
    return {
      id: `domain-${d.id}`,
      kind: "domain",
      href,
      label,
      isPrimary: d.isPrimary,
      isAutomatic: d.isAutomatic,
      redirectTo: d.redirectTo,
      httpsEnabled: d.httpsEnabled,
    };
  });

  const formattedHost = serverHost ? formatHostForUrl(serverHost) : "";
  const portLinks: AppLink[] = formattedHost
    ? ports.flatMap((p, index) => {
        if (!isPublicHttpPublishedPort(p)) return [];
        const port = toNum(p.publishedPort)!;
        return [
          {
            id: `port-${p.id ?? `${port}-${index}`}`,
            kind: "port" as const,
            href: `http://${formattedHost}:${port}`,
            label: `${formattedHost}:${port}`,
            port,
          },
        ];
      })
    : [];

  return [...domainLinks, ...dedupePortLinks(domainLinks, portLinks)];
}

function LinkBadges({ link }: { link: AppLink }) {
  const hasAny =
    link.isPrimary ||
    link.isAutomatic ||
    Boolean(link.redirectTo) ||
    (link.kind === "domain" && link.httpsEnabled === false) ||
    (link.kind === "port" && link.port != null);
  if (!hasAny) return null;
  return (
    <span className="flex w-full min-w-0 flex-wrap items-center gap-1">
      {link.isPrimary && <Badge tone="brand">primary</Badge>}
      {link.isAutomatic && <Badge tone="neutral">auto</Badge>}
      {link.redirectTo && (
        <Badge tone="neutral" className="block max-w-full truncate" title={`→ ${link.redirectTo}`}>
          → {link.redirectTo}
        </Badge>
      )}
      {link.kind === "domain" && link.httpsEnabled === false && (
        <Badge tone="neutral">http only</Badge>
      )}
      {link.kind === "port" && link.port != null && (
        <Badge tone="neutral">port {link.port}</Badge>
      )}
    </span>
  );
}

export type AppLinksProps = {
  domains: ReadonlyArray<AppLinkDomain> | undefined;
  domainsLoading: boolean;
  domainsError: unknown;
  portLinks: ReadonlyArray<AppLink>;
  portsLoading?: boolean;
  portsError?: unknown;
  onManageDomains: () => void;
};

/** Header link strip for an application: direct primary URL, copy button, and dropdown when multiple links exist. */
export function AppLinks({
  domains,
  domainsLoading,
  domainsError,
  portLinks,
  portsLoading = false,
  portsError = null,
  onManageDomains,
}: AppLinksProps) {
  const [copiedKey, setCopiedKey] = React.useState<string | null>(null);
  const [announcement, setAnnouncement] = React.useState("");
  const timerRef = React.useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  React.useEffect(() => () => clearTimeout(timerRef.current), []);

  const links = React.useMemo(() => {
    const domainLinks = buildAppLinks(domains ?? [], []);
    return [...domainLinks, ...dedupePortLinks(domainLinks, portLinks)];
  }, [domains, portLinks]);

  const copyUrl = React.useCallback(async (key: string, url: string) => {
    const ok = await copyText(url);
    clearTimeout(timerRef.current);
    if (!ok) {
      setCopiedKey(null);
      setAnnouncement("Could not copy URL");
      return;
    }
    setCopiedKey(key);
    setAnnouncement(`Copied ${url}`);
    timerRef.current = setTimeout(() => {
      setCopiedKey(null);
      setAnnouncement("");
    }, 2000);
  }, []);

  if (links.length === 0) {
    if (
      domainsLoading ||
      (domainsError && !domains) ||
      domains === undefined ||
      portsLoading ||
      (portsError && portLinks.length === 0)
    ) {
      return null;
    }
    return (
      <button
        type="button"
        onClick={onManageDomains}
        className="focus-ring inline-flex items-center gap-1.5 font-mono text-xs text-muted-foreground transition-colors hover:text-lime"
      >
        <GlobeIcon className="size-3.5 shrink-0" aria-hidden="true" />
        <span>No link yet · Add domain</span>
      </button>
    );
  }

  const primaryClickable = links.find((l) => l.href !== null);
  const displayFallback = links[0];

  return (
    <div className="flex min-w-0 flex-wrap items-center gap-1.5">
      {primaryClickable ? (
        <div className="flex min-w-0 max-w-full items-center gap-1">
          <a
            href={primaryClickable.href!}
            target="_blank"
            rel="noreferrer"
            title={primaryClickable.href!}
            className="focus-ring inline-flex min-w-0 max-w-md items-center gap-1.5 font-mono text-xs text-foreground transition-colors hover:text-lime"
          >
            <GlobeIcon className="size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
            <span className="min-w-0 truncate">{primaryClickable.href}</span>
            <ExternalLinkIcon className="size-3 shrink-0 text-muted-foreground" aria-hidden="true" />
          </a>
          <Button
            variant="ghost"
            size="icon-sm"
            className="shrink-0 text-muted-foreground hover:text-foreground"
            aria-label={`Copy ${primaryClickable.href}`}
            title={copiedKey === "primary" ? "Copied" : "Copy URL"}
            onClick={() => void copyUrl("primary", primaryClickable.href!)}
          >
            {copiedKey === "primary" ? (
              <CheckIcon className="size-3.5 text-lime" aria-hidden="true" />
            ) : (
              <CopyIcon className="size-3.5" aria-hidden="true" />
            )}
          </Button>
        </div>
      ) : (
        <span className="inline-flex min-w-0 max-w-full flex-wrap items-center gap-1.5 font-mono text-xs text-muted-foreground">
          <span className="inline-flex min-w-0 max-w-md items-center gap-1.5">
            <GlobeIcon className="size-3.5 shrink-0" aria-hidden="true" />
            <span className="min-w-0 truncate">{displayFallback.label}</span>
          </span>
          <LinkBadges link={displayFallback} />
        </span>
      )}

      {links.length > 1 && (
        <DropdownMenu>
          <DropdownMenuTrigger asChild>
            <Button variant="outline" size="sm" className="gap-1.5 px-2 font-mono text-xs">
              <Link2Icon className="size-3.5 text-muted-foreground" aria-hidden="true" />
              <span>Links</span>
              <span className="tabular text-muted-foreground">{links.length}</span>
              <ChevronDownIcon className="size-3.5 text-muted-foreground" aria-hidden="true" />
            </Button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="start" className="max-w-[26rem] min-w-[18rem]">
            {links.map((link) => (
              <DropdownMenuGroup key={link.id} className="flex items-start gap-1" aria-label={link.label}>
                {link.href ? (
                  <DropdownMenuItem
                    asChild
                    className="min-w-0 flex-1 flex-col items-start gap-1 py-1.5"
                  >
                    <a
                      href={link.href}
                      target="_blank"
                      rel="noreferrer"
                      aria-label={linkAccessibleName(link)}
                      className="w-full min-w-0"
                    >
                      <span className="flex w-full min-w-0 items-center gap-1.5 font-mono text-xs">
                        <ExternalLinkIcon className="!size-3 shrink-0" aria-hidden="true" />
                        <span className="min-w-0 truncate">{link.label}</span>
                      </span>
                      <LinkBadges link={link} />
                    </a>
                  </DropdownMenuItem>
                ) : (
                  <DropdownMenuItem
                    disabled
                    aria-label={linkAccessibleName(link)}
                    className="min-w-0 flex-1 flex-col items-start gap-1 py-1.5"
                  >
                    <span className="flex w-full min-w-0 items-center gap-1.5 font-mono text-xs">
                      <GlobeIcon className="!size-3 shrink-0" aria-hidden="true" />
                      <span className="min-w-0 truncate">{link.label}</span>
                    </span>
                    <LinkBadges link={link} />
                  </DropdownMenuItem>
                )}
                {link.href && (
                  <DropdownMenuItem
                    className="shrink-0 self-center px-1.5 py-1.5"
                    aria-label={`Copy ${link.href}`}
                    title={copiedKey === link.id ? "Copied" : "Copy URL"}
                    onSelect={(e) => {
                      e.preventDefault();
                      void copyUrl(link.id, link.href!);
                    }}
                  >
                    {copiedKey === link.id ? (
                      <CheckIcon className="!size-3.5 !text-lime" aria-hidden="true" />
                    ) : (
                      <CopyIcon className="!size-3.5" aria-hidden="true" />
                    )}
                  </DropdownMenuItem>
                )}
              </DropdownMenuGroup>
            ))}
            <DropdownMenuSeparator />
            <DropdownMenuItem onSelect={onManageDomains} className="text-xs">
              <GlobeIcon aria-hidden="true" />
              Manage domains
            </DropdownMenuItem>
          </DropdownMenuContent>
        </DropdownMenu>
      )}
      <span className="sr-only" aria-live="polite">
        {announcement}
      </span>
    </div>
  );
}
