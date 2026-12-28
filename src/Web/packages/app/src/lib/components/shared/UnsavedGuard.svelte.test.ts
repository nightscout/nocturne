import { beforeEach, describe, expect, it, onTestFinished, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";

const { goto, hardNavigate } = vi.hoisted(() => ({
  goto: vi.fn(async (_url: URL) => {}),
  hardNavigate: vi.fn((_url: string) => {}),
}));
vi.mock("#lib/navigation/hard-navigate.js", () => ({ hardNavigate }));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto,
}));

import { tryToLeave } from "#lib/test-stubs/app-navigation.js";
import UnsavedGuard from "./UnsavedGuard.svelte";

const question = () => page.getByRole("alertdialog");

describe("UnsavedGuard", () => {
  beforeEach(() => {
    goto.mockClear();
    hardNavigate.mockClear();
  });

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

    expect(tryToLeave("/alerts/new?step=2", { type: "goto", shallow: true })).toBe(false);
    expect(question().query()).toBeNull();
  });

  it("asks on going back to an entry that shallow routing made", async () => {
    await render(UnsavedGuard, { dirty: true });

    expect(tryToLeave("/reports/treatments", { type: "popstate", shallow: true })).toBe(true);
    await expect.element(question()).toBeVisible();
  });

  it("asks again when the way back it opened did not finish", async () => {
    const go = vi.spyOn(history, "go").mockImplementation(() => {});
    onTestFinished(() => go.mockRestore());
    await render(UnsavedGuard, { dirty: true });

    tryToLeave("/reports/treatments", { type: "popstate", delta: -2 });
    await question().getByRole("button", { name: "Leave" }).click();
    await vi.waitFor(() => expect(go).toHaveBeenCalledExactlyOnceWith(-2));
    expect(goto).not.toHaveBeenCalled();

    const complete = Promise.reject<void>(new Error("navigation aborted"));
    expect(tryToLeave("/reports/treatments", { type: "popstate", delta: -2, complete })).toBe(
      false
    );
    await complete.catch(() => {});
    expect(tryToLeave("/alerts")).toBe(true);
  });

  it("opens an address outside the app as the browser does, without a second question", async () => {
    await render(UnsavedGuard, { dirty: true });

    expect(tryToLeave("/docs", { willUnload: true })).toBe(true);
    await question().getByRole("button", { name: "Leave" }).click();

    await vi.waitFor(() => expect(hardNavigate).toHaveBeenCalledOnce());
    expect(new URL(hardNavigate.mock.calls[0][0]).pathname).toBe("/docs");
    expect(goto).not.toHaveBeenCalled();
    expect(tryToLeave(null)).toBe(false);
  });

  it("leaves a reload to the browser's own question", async () => {
    await render(UnsavedGuard, { dirty: true });

    expect(tryToLeave(null)).toBe(true);
    expect(question().query()).toBeNull();
  });
});
