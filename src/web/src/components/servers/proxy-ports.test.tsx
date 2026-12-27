import * as React from "react";
import { describe, expect, it, vi } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { fakeApi, makeServer, problem } from "@/test/servers-fixtures";
import { ProxyPortsForm } from "./proxy-ports";

function setup(server = makeServer({ proxyHttpPort: 18080, proxyHttpsPort: 18443 }), setProxyPorts = vi.fn().mockResolvedValue({})) {
  const onSaved = vi.fn();
  render(<ProxyPortsForm server={server} api={fakeApi({ setProxyPorts })} onSaved={onSaved} />);
  return { server, setProxyPorts, onSaved, user: userEvent.setup() };
}

async function fill(user: ReturnType<typeof userEvent.setup>, label: string, value: string) {
  await user.clear(screen.getByLabelText(label));
  await user.type(screen.getByLabelText(label), value);
}

describe("ProxyPortsForm", () => {
  it("moves the proxy to 80 and 443 and says what other ports mean until then", async () => {
    const { server, setProxyPorts, onSaved, user } = setup();
    expect(screen.getByRole("note")).toHaveTextContent(/next to another one/);
    const button = screen.getByRole("button", { name: "Move the proxy" });
    expect(button).toBeDisabled();
    await fill(user, "HTTP port", "80");
    await fill(user, "HTTPS port", "443");
    await user.click(button);
    await waitFor(() => expect(setProxyPorts).toHaveBeenCalledWith(server.id, { httpPort: 80, httpsPort: 443 }));
    expect(onSaved).toHaveBeenCalled();
  });

  it("shows why the server refused a port and keeps what was typed", async () => {
    const refuse = vi.fn().mockRejectedValue(problem(502, "proxy.ports_failed", "port 80 is used by the container coolify-proxy"));
    const { onSaved, user } = setup(undefined, refuse);
    await fill(user, "HTTP port", "80");
    await user.click(screen.getByRole("button", { name: "Move the proxy" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("coolify-proxy");
    expect(screen.getByLabelText("HTTP port")).toHaveValue("80");
    expect(onSaved).not.toHaveBeenCalled();
  });

  it("has no note on the standard ports", () => {
    setup(makeServer({ proxyHttpPort: 80, proxyHttpsPort: 443 }));
    expect(screen.queryByRole("note")).not.toBeInTheDocument();
  });
});
