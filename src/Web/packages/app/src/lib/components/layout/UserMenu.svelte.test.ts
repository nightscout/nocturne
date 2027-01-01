import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";

import Harness from "./UserMenuHarness.test.svelte";

describe("UserMenu", () => {
  it("loads the membership request dialog when it is first opened", async () => {
    await render(Harness, {
      user: { subjectId: "guest-1", name: "Guest user", roles: [], permissions: [] },
      isGuestSession: true,
    });

    const dialog = page.getByTestId("request-membership-dialog");
    expect(dialog.elements()).toHaveLength(0);

    await page.getByRole("button", { name: /Guest user/ }).click();
    await page.getByRole("menuitem", { name: "Request membership" }).click();

    await expect.element(dialog).toBeVisible();
  });

  it("names the sign-in link when the sidebar shows only its icon", async () => {
    await render(Harness, { user: null, collapsed: true });

    await expect.element(page.getByRole("link", { name: "Sign in" })).toBeVisible();
  });
});
