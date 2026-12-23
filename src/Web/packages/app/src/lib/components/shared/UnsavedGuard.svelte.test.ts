import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";

const { goto } = vi.hoisted(() => ({ goto: vi.fn(async (_url: URL) => {}) }));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto,
}));

import { tryToLeave } from "#lib/test-stubs/app-navigation.js";
import UnsavedGuard from "./UnsavedGuard.svelte";

const question = () => page.getByRole("alertdialog");

describe("UnsavedGuard", () => {
  beforeEach(() => goto.mockClear());

  it("lets a person leave a page with nothing to lose", async () => {
    await render(UnsavedGuard, { dirty: false });

    expect(tryToLeave("/alerts")).toBe(false);
    expect(question().query()).toBeNull();
  });

  it("holds the navigation, and goes on when the person leaves", async () => {
    await render(UnsavedGuard, { dirty: true });

    expect(tryToLeave("/alerts")).toBe(true);
    await question().getByRole("button", { name: "Leave" }).click();

    await vi.waitFor(() => expect(goto).toHaveBeenCalledOnce());
    expect(goto.mock.calls[0][0].pathname).toBe("/alerts");
  });

  it("stays when the person stays", async () => {
    await render(UnsavedGuard, { dirty: true });

    tryToLeave("/alerts");
    await question().getByRole("button", { name: "Stay" }).click();

    await expect.element(question()).not.toBeInTheDocument();
    expect(goto).not.toHaveBeenCalled();
  });

  it("does not ask when only the state of the page changes", async () => {
    await render(UnsavedGuard, { dirty: true });

    expect(tryToLeave("/alerts/new?step=2", { shallow: true })).toBe(false);
    expect(question().query()).toBeNull();
  });

  it("leaves a reload to the browser's own question", async () => {
    await render(UnsavedGuard, { dirty: true });

    expect(tryToLeave(null)).toBe(true);
    expect(question().query()).toBeNull();
  });
});
