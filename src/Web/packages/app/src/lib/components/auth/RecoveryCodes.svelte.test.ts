import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";

interface Navigation {
  type: string;
  willUnload: boolean;
  to: { url: URL } | null;
  cancel: () => void;
}

const { copyToClipboard, nav } = vi.hoisted(() => ({
  copyToClipboard: vi.fn(),
  nav: {
    guard: undefined as ((navigation: Navigation) => void) | undefined,
    goto: vi.fn(async (_url: URL) => {}),
    hardNavigate: vi.fn((_url: string) => {}),
  },
}));

vi.mock("#lib/utils/index.js", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  copyToClipboard,
}));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  goto: nav.goto,
  beforeNavigate: (guard: (navigation: Navigation) => void) => (nav.guard = guard),
}));
vi.mock("#lib/navigation/hard-navigate.js", () => ({ hardNavigate: nav.hardNavigate }));

import RecoveryCodes from "./RecoveryCodes.svelte";
import { holdsUnsavedSignIn } from "./unsaved-sign-in";

const codes = ["AAAA-BBBB", "CCCC-DDDD", "EEEE-FFFF", "GGGG-HHHH"];

describe("RecoveryCodes save gate", () => {
  beforeEach(() => {
    copyToClipboard.mockReset();
  });

  it("keeps Done disabled until the codes are confirmed written down, then continues", async () => {
    const onContinue = vi.fn();
    await render(RecoveryCodes, {
      props: { codes, onContinue, continueLabel: "Done" },
    });

    const done = page.getByRole("button", { name: "Done" });
    await expect.element(done).toBeVisible();
    await expect.element(done).toBeDisabled();

    await page.getByRole("checkbox").click();

    await expect.element(done).toBeEnabled();
    await done.click();
    expect(onContinue).toHaveBeenCalledOnce();
  });

  it("does not open the gate on a failed clipboard write", async () => {
    copyToClipboard.mockResolvedValue(false);
    const onContinue = vi.fn();
    await render(RecoveryCodes, {
      props: { codes, onContinue, continueLabel: "Done" },
    });

    await page.getByRole("button", { name: "Copy recovery codes" }).click();

    await expect.element(page.getByText(/browser blocked clipboard access/)).toBeVisible();
    await expect.element(page.getByRole("button", { name: "Done" })).toBeDisabled();
  });
});

describe("RecoveryCodes on screen", () => {
  it("holds off a reload while the codes show, and not once they are gone", async () => {
    const view = await render(RecoveryCodes, { props: { codes, onContinue: vi.fn() } });
    await expect.element(page.getByText("AAAA-BBBB")).toBeVisible();
    expect(holdsUnsavedSignIn()).toBe(true);

    view.unmount();

    expect(holdsUnsavedSignIn()).toBe(false);
  });

  it("holds off nothing when no codes were returned", async () => {
    const view = await render(RecoveryCodes, { props: { codes: [], onContinue: vi.fn() } });
    await expect.element(page.getByText("No recovery codes were returned.")).toBeVisible();

    expect(holdsUnsavedSignIn()).toBe(false);
    view.unmount();
  });
});

describe("RecoveryCodes when the person leaves", () => {
  /** Whether the guard stopped a navigation, as SvelteKit asks it. */
  function navigate(type: string, to: string | null, willUnload = false): boolean {
    let cancelled = false;
    nav.guard?.({
      type,
      willUnload,
      to: to === null ? null : { url: new URL(to, window.location.href) },
      cancel: () => (cancelled = true),
    });
    return cancelled;
  }

  const question = () =>
    page.getByRole("alertdialog", { name: "Leave without saving your codes?" });

  beforeEach(() => {
    copyToClipboard.mockReset().mockResolvedValue(true);
    nav.guard = undefined;
    nav.goto.mockClear();
    nav.hardNavigate.mockClear();
  });

  it("asks before a link takes the page away, and stays on Stay", async () => {
    const onAbandon = vi.fn();
    await render(RecoveryCodes, { props: { codes, onContinue: vi.fn(), onAbandon } });

    expect(navigate("link", "/auth/login")).toBe(true);

    await expect.element(question()).toBeVisible();
    await expect.element(question()).toMatchTextContent("You will not see them again.");
    await page.getByRole("button", { name: "Stay" }).click();

    await expect.element(question()).not.toBeInTheDocument();
    await expect.element(page.getByText("AAAA-BBBB")).toBeVisible();
    expect(nav.goto).not.toHaveBeenCalled();
    expect(onAbandon).not.toHaveBeenCalled();
    expect(navigate("link", "/auth/login")).toBe(true);
  });

  it("follows the link once the person chooses to leave", async () => {
    const onAbandon = vi.fn();
    await render(RecoveryCodes, { props: { codes, onContinue: vi.fn(), onAbandon } });
    navigate("link", "/auth/login?returnUrl=%2F");

    await page.getByRole("button", { name: "Leave", exact: true }).click();

    await vi.waitFor(() => expect(nav.goto).toHaveBeenCalledOnce());
    expect(nav.goto.mock.calls[0]![0].href).toBe(
      new URL("/auth/login?returnUrl=%2F", window.location.href).href
    );
    expect(onAbandon).toHaveBeenCalledOnce();
  });

  it("loads a page outside the app in full, without a second question from the browser", async () => {
    await render(RecoveryCodes, { props: { codes, onContinue: vi.fn() } });
    expect(navigate("link", "/docs", true)).toBe(true);

    await page.getByRole("button", { name: "Leave", exact: true }).click();

    await vi.waitFor(() =>
      expect(nav.hardNavigate).toHaveBeenCalledWith(new URL("/docs", window.location.href).href)
    );
    expect(nav.goto).not.toHaveBeenCalled();
    expect(navigate("leave", null, true)).toBe(false);
  });

  it("has the browser ask before a reload or a closed tab", async () => {
    await render(RecoveryCodes, { props: { codes, onContinue: vi.fn() } });

    expect(navigate("leave", null, true)).toBe(true);

    await expect.element(question()).not.toBeInTheDocument();
  });

  it.each([
    ["copied", () => page.getByRole("button", { name: "Copy recovery codes" }).click()],
    ["confirmed as written down", () => page.getByRole("checkbox").click()],
  ])("asks nothing once the codes are %s", async (_, save) => {
    await render(RecoveryCodes, { props: { codes, onContinue: vi.fn(), continueLabel: "Done" } });
    await save();
    await expect.element(page.getByRole("button", { name: "Done" })).toBeEnabled();

    expect(navigate("link", "/auth/login")).toBe(false);
    expect(navigate("leave", null, true)).toBe(false);
  });

  it("asks nothing when there are no codes to save", async () => {
    await render(RecoveryCodes, { props: { codes: [], onContinue: vi.fn() } });

    expect(navigate("link", "/auth/login")).toBe(false);
  });

  it("lets the app navigate under codes that stay on screen, and still asks before they go", async () => {
    await render(RecoveryCodes, {
      props: { codes, onContinue: vi.fn(), survivesNavigation: true },
    });

    expect(navigate("goto", "/calendar")).toBe(false);
    expect(navigate("leave", null, true)).toBe(true);
    expect(navigate("link", "/docs", true)).toBe(true);
  });
});
