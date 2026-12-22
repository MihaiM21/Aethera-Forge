import * as React from "react";
import { describe, expect, it } from "vitest";
import { render, screen } from "@testing-library/react";
import { StatusBarView } from "./status-bar";

describe("StatusBarView", () => {
  it("renders a 0.x version with the beta warning badge", () => {
    render(<StatusBarView status={{ state: "connected", servers: 2, jobsRunning: 0, version: "0.2.5" }} />);
    expect(screen.getByText("v0.2.5")).toBeInTheDocument();
    const beta = screen.getByText("beta");
    expect(beta).toBeInTheDocument();
    expect(beta).toHaveAttribute(
      "title",
      "Aethera 0.x is beta: the API and the configuration may change. Back up before updating.",
    );
  });

  it("renders a 1.0+ version without the beta badge", () => {
    render(<StatusBarView status={{ state: "connected", servers: 1, jobsRunning: 0, version: "1.0.0" }} />);
    expect(screen.getByText("v1.0.0")).toBeInTheDocument();
    expect(screen.queryByText("beta")).not.toBeInTheDocument();
  });

  it("handles 0.0.0-dev as beta and 1.0.0-beta.1 without the 0.x beta badge", () => {
    const { rerender } = render(
      <StatusBarView status={{ state: "connected", servers: 1, jobsRunning: 0, version: "0.0.0-dev" }} />,
    );
    expect(screen.getByText("v0.0.0-dev")).toBeInTheDocument();
    expect(screen.getByText("beta")).toBeInTheDocument();

    rerender(<StatusBarView status={{ state: "connected", servers: 1, jobsRunning: 0, version: "1.0.0-beta.1" }} />);
    expect(screen.getByText("v1.0.0-beta.1")).toBeInTheDocument();
    expect(screen.queryByText("beta")).not.toBeInTheDocument();
  });

  it("strips a leading v and trims whitespace", () => {
    const { rerender } = render(
      <StatusBarView status={{ state: "connected", servers: null, jobsRunning: null, version: " v0.2.5 " }} />,
    );
    expect(screen.getByText("v0.2.5")).toBeInTheDocument();
    expect(screen.queryByText(/vv/)).not.toBeInTheDocument();
    expect(screen.getByText("beta")).toBeInTheDocument();

    rerender(<StatusBarView status={{ state: "connected", servers: null, jobsRunning: null, version: "V2.1.0" }} />);
    expect(screen.getByText("v2.1.0")).toBeInTheDocument();
    expect(screen.queryByText("beta")).not.toBeInTheDocument();
  });

  it("omits the version and beta badge when version is null or blank", () => {
    const { rerender } = render(
      <StatusBarView status={{ state: "connected", servers: 1, jobsRunning: 0, version: null }} />,
    );
    expect(screen.queryByText("beta")).not.toBeInTheDocument();
    expect(screen.queryByText(/^v/i)).not.toBeInTheDocument();

    rerender(<StatusBarView status={{ state: "unavailable", servers: null, jobsRunning: null, version: "   " }} />);
    expect(screen.queryByText("beta")).not.toBeInTheDocument();
    expect(screen.queryByText(/^v/i)).not.toBeInTheDocument();

    rerender(<StatusBarView status={{ state: "unavailable", servers: null, jobsRunning: null, version: "v" }} />);
    expect(screen.queryByText("beta")).not.toBeInTheDocument();
    expect(screen.queryByText(/^v/i)).not.toBeInTheDocument();
  });
});
