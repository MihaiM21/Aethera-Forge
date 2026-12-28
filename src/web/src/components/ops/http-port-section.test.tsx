import * as React from "react";
import { describe, expect, it, vi } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { fakeResources } from "@/test/resources-fixtures";
import { HttpPortSection, movedUrl } from "./http-port-section";

const dto = (over: Record<string, unknown> = {}) => ({ port: 8080, available: true, state: "idle", targetPort: null, message: null, updatedAt: null, ...over });

function setup(httpPort: ReturnType<typeof vi.fn>, setHttpPort = vi.fn().mockResolvedValue(dto({ state: "requested", targetPort: 8090 }))) {
  render(<HttpPortSection index="05" href="http://203.0.113.5:8080/settings/" api={fakeResources({ system: { httpPort, setHttpPort } })} />);
  return { setHttpPort, user: userEvent.setup() };
}

describe("movedUrl", () => {
  it("only follows the port when the page was opened on it", () => {
    expect(movedUrl("http://203.0.113.5:8080/settings/", 8080, 8090)).toBe("http://203.0.113.5:8090/settings/");
    expect(movedUrl("https://aethera.example.com/settings/", 8080, 8090)).toBeNull();
    expect(movedUrl("http://127.0.0.1:9000/", 8080, 8090)).toBeNull();
    expect(movedUrl("http://203.0.113.5:8080/", null, 8090)).toBeNull();
  });
});

describe("HttpPortSection", () => {
  it("asks the updater and links to the new address before the old one stops answering", async () => {
    const httpPort = vi.fn().mockResolvedValueOnce(dto()).mockResolvedValue(dto({ state: "applying", targetPort: 8090, message: "Restarting the control plane on port 8090" }));
    const { setHttpPort, user } = setup(httpPort);
    await user.type(await screen.findByLabelText("New port"), "8090");
    await user.click(screen.getByRole("button", { name: "Change port" }));
    await waitFor(() => expect(setHttpPort).toHaveBeenCalledWith(8090));
    expect(await screen.findByRole("link", { name: "http://203.0.113.5:8090/settings/" })).toBeInTheDocument();
    expect(await screen.findByText(/Restarting the control plane on port 8090/)).toBeInTheDocument();
  });

  it("shows why a change failed and offers no link to a port that does not answer", async () => {
    setup(vi.fn().mockResolvedValue(dto({ state: "failed", targetPort: 443, message: "Port 443 is used by something else on this machine; the UI stays on port 8080." })));
    expect(await screen.findByRole("status")).toHaveTextContent("the UI stays on port 8080");
    expect(screen.queryByRole("link")).not.toBeInTheDocument();
  });

  it("without an updater that can do it, it gives the command for the host", async () => {
    setup(vi.fn().mockResolvedValue(dto({ available: false })));
    expect(await screen.findByRole("note")).toHaveTextContent("sudo aethera port 8090");
    expect(screen.queryByLabelText("New port")).not.toBeInTheDocument();
  });
});
