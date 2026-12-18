import { afterEach, describe, expect, it, vi } from "vitest";
import { copyText } from "./common";

/** jsdom has no execCommand; the legacy path is what a panel served over plain http uses (no navigator.clipboard). */
function stubLegacyCopy(result = true) {
  const seen: { parent: Element | null; active: Element | null; value: string }[] = [];
  Object.defineProperty(document, "execCommand", {
    configurable: true,
    value: vi.fn((cmd: string) => {
      const ta = document.activeElement as HTMLTextAreaElement | null;
      seen.push({ parent: ta?.parentElement ?? null, active: ta, value: ta?.value ?? "" });
      return cmd === "copy" && result;
    }),
  });
  return seen;
}

describe("copyText legacy path", () => {
  afterEach(() => {
    document.body.innerHTML = "";
    Object.defineProperty(navigator, "clipboard", { value: undefined, configurable: true });
    vi.restoreAllMocks();
  });

  it("copies from a textarea inside the open dialog so its focus trap does not eat the selection", async () => {
    Object.defineProperty(navigator, "clipboard", { value: undefined, configurable: true });
    const seen = stubLegacyCopy();
    document.body.innerHTML = `<div role="dialog"><button id="copy">Copy</button></div>`;
    const button = document.getElementById("copy")!;
    button.focus();

    expect(await copyText("s3cr3t")).toBe(true);

    expect(seen).toHaveLength(1);
    expect(seen[0].value).toBe("s3cr3t");
    expect(seen[0].parent).toBe(document.querySelector('[role="dialog"]'));
    expect(document.querySelector("textarea")).toBeNull();
    expect(document.activeElement).toBe(button);
  });

  it("uses the body outside a dialog and reports failure", async () => {
    Object.defineProperty(navigator, "clipboard", { value: undefined, configurable: true });
    const seen = stubLegacyCopy(false);
    expect(await copyText("x")).toBe(false);
    expect(seen[0].parent).toBe(document.body);
    expect(document.querySelector("textarea")).toBeNull();
  });

  it("falls back when navigator.clipboard rejects", async () => {
    Object.defineProperty(navigator, "clipboard", { value: { writeText: vi.fn().mockRejectedValue(new Error("denied")) }, configurable: true });
    const seen = stubLegacyCopy();
    expect(await copyText("y")).toBe(true);
    expect(seen).toHaveLength(1);
  });
});
