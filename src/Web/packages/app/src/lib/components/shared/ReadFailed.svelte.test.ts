import { describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import ReadFailed from "./ReadFailed.svelte";

const tryAgain = page.getByRole("button", { name: "Try again" });

describe("ReadFailed", () => {
  it("offers no retry when the reader gives none", async () => {
    await render(ReadFailed, { message: "Could not load the notes." });

    await expect.element(page.getByText("Could not load the notes.")).toBeVisible();
    expect(tryAgain.elements()).toHaveLength(0);
  });

  it("waits for the read, and can be asked again when that read fails too", async () => {
    let fail!: (reason: unknown) => void;
    const onRetry = vi.fn(() => new Promise<void>((_, reject) => (fail = reject)));
    await render(ReadFailed, { message: "Could not load the notes.", onRetry });

    await tryAgain.click();
    await expect.element(tryAgain).toBeDisabled();
    fail(new Error("no answer"));

    await expect.element(tryAgain).toBeEnabled();
    expect(onRetry).toHaveBeenCalledOnce();
  });
});
