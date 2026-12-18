import * as React from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { Dialog, DialogContent, DialogDescription, DialogTitle } from "@/components/ui/dialog";
import { CopyButton, copyText } from "./common";

const SECRET = "gyrDssQgFPSPCM9zHgjuYXjuPapcLrYd";

/** No async Clipboard API: what the page sees over plain http on a LAN address (not a secure context). */
function withoutClipboardApi() {
  Object.defineProperty(navigator, "clipboard", { value: undefined, configurable: true });
}

/** user-event's setup() installs its own clipboard stub; hide it again so the click takes the legacy path. */
async function clickWithoutClipboardApi(element: Element) {
  const user = userEvent.setup();
  withoutClipboardApi();
  await user.click(element);
}

function withExecCommand(impl: (command: string) => boolean) {
  const fn = vi.fn(impl);
  Object.defineProperty(document, "execCommand", { value: fn, configurable: true });
  return fn;
}

beforeEach(withoutClipboardApi);

afterEach(() => {
  Reflect.deleteProperty(navigator, "clipboard");
  Reflect.deleteProperty(document, "execCommand");
});

describe("copyText without the Clipboard API", () => {
  it("does not claim success when execCommand answers true but nothing is selected", async () => {
    // What a focus trap does: it takes the focus back and the selection is gone, yet execCommand("copy") still answers true.
    withExecCommand(() => {
      (document.querySelector("textarea") as HTMLTextAreaElement).setSelectionRange(0, 0);
      return true;
    });
    await expect(copyText(SECRET)).resolves.toBe(false);
  });

  it("selects the whole text before it copies", async () => {
    let selected = "";
    withExecCommand(() => {
      const ta = document.activeElement as HTMLTextAreaElement;
      selected = ta.value.slice(ta.selectionStart, ta.selectionEnd);
      return true;
    });
    await expect(copyText(SECRET)).resolves.toBe(true);
    expect(selected).toBe(SECRET);
  });
});

describe("CopyButton in a modal dialog", () => {
  it("copies inside a real Radix dialog and says so", async () => {
    let host: Element | null = null;
    let selected = "";
    withExecCommand(() => {
      const ta = document.activeElement as HTMLTextAreaElement;
      host = ta.closest('[role="dialog"]');
      selected = ta.value.slice(ta.selectionStart, ta.selectionEnd);
      return true;
    });
    render(
      <Dialog open>
        <DialogContent>
          <DialogTitle>Reveal POSTGRES_PASSWORD</DialogTitle>
          <DialogDescription>Revealing a secret.</DialogDescription>
          <CopyButton text={SECRET} />
        </DialogContent>
      </Dialog>,
    );
    await clickWithoutClipboardApi(screen.getByRole("button", { name: "Copy" }));
    await waitFor(() => expect(screen.getByRole("button", { name: "Copied" })).toBeInTheDocument());
    expect(host).toBe(screen.getByRole("dialog"));
    expect(selected).toBe(SECRET);
    expect(screen.getByRole("dialog").querySelector("textarea")).toBeNull();
    expect(document.activeElement).toBe(screen.getByRole("button", { name: "Copied" }));
  });

  it("stays on Copy when the copy did not work", async () => {
    withExecCommand(() => false);
    render(<CopyButton text={SECRET} />);
    await clickWithoutClipboardApi(screen.getByRole("button", { name: "Copy" }));
    expect(screen.getByRole("button", { name: "Copy" })).toBeInTheDocument();
  });
});
