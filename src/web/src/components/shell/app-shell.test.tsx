import * as React from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { render, screen } from "@testing-library/react";
import { TooltipProvider } from "@/components/ui/tooltip";

vi.mock("next/navigation", () => ({
  usePathname: () => "/dashboard",
  useRouter: () => ({ push: vi.fn(), replace: vi.fn() }),
}));
vi.mock("@/components/theme/theme-provider", () => ({
  useTheme: () => ({ preference: "dark", resolved: "dark", setPreference: vi.fn(), toggle: vi.fn() }),
}));
vi.mock("@/lib/auth/auth-context", () => ({
  useAuth: () => ({
    me: {
      user: { displayName: "Ada Lovelace", email: "ada@example.com" },
      organization: { name: "Aethera" },
      role: "owner",
    },
    logout: vi.fn(),
  }),
}));
vi.mock("@/hooks/use-connection-status", () => ({
  useConnectionStatus: () => ({ state: "connected", servers: 1, jobsRunning: 0, version: "0.1.0" }),
}));
vi.mock("@/lib/servers/api", () => ({
  serversApi: { list: vi.fn().mockResolvedValue({ items: [], nextCursor: null }) },
}));

import { AppShell } from "./app-shell";

describe("AppShell scroll containment", () => {
  afterEach(() => {
    window.localStorage.removeItem("aethera-sidebar");
  });

  it("contains absolutely positioned descendants within the main and sidebar scrollports", () => {
    window.localStorage.setItem("aethera-sidebar", "open");
    render(
      <TooltipProvider>
        <AppShell>
          <p>
            <span className="sr-only">Warning: </span>Alert row
          </p>
        </AppShell>
      </TooltipProvider>,
    );

    const main = screen.getByRole("main");
    expect(main).toHaveClass("relative", "min-h-0", "flex-1", "overflow-y-auto");

    const dotGrid = main.parentElement;
    expect(dotGrid).toHaveAttribute("data-slot", "dot-grid");
    expect(dotGrid).toHaveClass("flex", "min-h-0", "min-w-0", "flex-1", "flex-col", "overflow-hidden");

    const contentColumn = dotGrid?.parentElement?.parentElement;
    expect(contentColumn).toHaveClass("flex", "min-h-0", "min-w-0", "flex-1", "flex-col");

    const sidebarNav = screen.getByRole("navigation", { name: "Sections" });
    expect(sidebarNav).toHaveClass("relative", "min-h-0", "flex-1", "overflow-y-auto");
  });
});
