import { describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import ReadFailed from "./ReadFailed.svelte";

const message = "Could not load the notes.";
const tryAgain = page.getByRole("button", { name: "Try again" });

describe("ReadFailed", () => {
  it("offers no retry without the read", async () => {
    await render(ReadFailed, { message });

    await expect.element(page.getByText(message)).toBeVisible();
    expect(tryAgain.elements()).toHaveLength(0);
  });

  it("reads once at a time, keeps the focus, and says again that the read failed", async () => {
    let fail!: (reason: unknown) => void;
    const refresh = vi.fn(() => new Promise<void>((_, reject) => (fail = reject)));
    await render(ReadFailed, { message, query: { refresh } });

    await tryAgain.click();
    await expect.element(page.getByRole("status")).toMatchTextContent("Loading");
    await expect.element(tryAgain).toHaveAttribute("aria-disabled", "true");
    (tryAgain.element() as HTMLElement).click();
    expect(refresh).toHaveBeenCalledOnce();
    fail(new Error("no answer"));

    await expect.element(page.getByText(message)).toBeVisible();
    await expect.element(tryAgain).toHaveFocus();
    await tryAgain.click();
    expect(refresh).toHaveBeenCalledTimes(2);
  });
});
