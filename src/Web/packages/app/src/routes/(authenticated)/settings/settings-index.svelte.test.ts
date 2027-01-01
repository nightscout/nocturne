import { describe, expect, it } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import SettingsPage from "./+page.svelte";
import type { PageData } from "./$types";

async function open(tenantless: boolean, isPlatformAdmin: boolean) {
  pageState.data = { tenantless, effectivePermissions: tenantless ? [] : ["*"] };
  await render(SettingsPage, {
    data: { isPlatformAdmin } as PageData,
    params: {},
    form: null,
  } as never);
}

const headings = () =>
  page
    .getByRole("heading", { level: 2 })
    .elements()
    .map((heading) => heading.textContent);

describe("the settings index", () => {
  it("has the site and help pages at the address of a site", async () => {
    await open(false, true);

    await expect.element(page.getByRole("heading", { name: "Platform" })).toBeVisible();
    expect(headings()).toEqual(["My settings", "Site settings", "Platform", "Help"]);
  });

  it("has no page of a site at the address that names none", async () => {
    await open(true, true);

    await expect.element(page.getByRole("heading", { name: "Platform" })).toBeVisible();
    expect(headings()).toEqual(["My settings", "Platform"]);
    expect(page.getByRole("link", { name: /Notifications/ }).elements()).toHaveLength(0);
  });

  it("has no Platform group for a person who does not administer the server", async () => {
    await open(true, false);

    await expect.element(page.getByRole("link", { name: /Account/ })).toBeVisible();
    expect(headings()).toEqual(["My settings"]);
  });
});
