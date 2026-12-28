import { describe, expect, it } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import PermissionCategorySelector from "./PermissionCategorySelector.svelte";

const lockReason = "You cannot change a permission that you cannot give.";

async function openGlucoseMenu() {
  await page.getByText("Read", { exact: true }).click();
}

const disabled = (name: string) =>
  expect.element(page.getByRole("option", { name, exact: true })).toHaveAttribute("data-disabled");
const enabled = (name: string) =>
  expect
    .element(page.getByRole("option", { name, exact: true }))
    .not.toHaveAttribute("data-disabled");

describe("PermissionCategorySelector with refused and locked atoms", () => {
  it("disables a level holding a refused atom and leaves the others", async () => {
    await render(PermissionCategorySelector, {
      selected: ["glucose.read"],
      refusedAtoms: ["glucose.readwrite"],
    });

    await openGlucoseMenu();

    await disabled("Read & write");
    await enabled("Read");
    await enabled("No access");
  });

  it("disables every level that would remove a locked atom", async () => {
    await render(PermissionCategorySelector, {
      selected: ["glucose.read"],
      lockedAtoms: ["glucose.read"],
    });

    await openGlucoseMenu();

    await enabled("Read");
    await disabled("No access");
  });

  it("disables a level that would add a locked atom, and leaves the others", async () => {
    await render(PermissionCategorySelector, {
      selected: ["glucose.read"],
      lockedAtoms: ["glucose.readwrite"],
    });

    await openGlucoseMenu();

    await disabled("Read & write");
    await enabled("Read");
    await enabled("No access");
  });

  it("disables nothing, and gives no reason, when neither list is given", async () => {
    await render(PermissionCategorySelector, { selected: ["glucose.read"] });

    await openGlucoseMenu();

    await enabled("Read & write");
    expect(page.getByText(lockReason).elements()).toHaveLength(0);
  });

  it("says why a lock disables a level, on the controls it applies to, when the permission is not held", async () => {
    await render(PermissionCategorySelector, {
      selected: ["glucose.read"],
      lockedAtoms: ["glucose.readwrite"],
    });

    await expect.element(page.getByText(lockReason)).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Read", exact: true }))
      .toHaveAccessibleDescription(lockReason);
    expect(document.querySelectorAll("[aria-describedby$='-lock']")).toHaveLength(1);
  });

  it.each([
    ["the selector is read-only", { readonly: true }],
    ["a role gives the level", { grantedByRoles: ["glucose.read"] }],
  ])("gives no lock reason when %s", async (_, extra) => {
    await render(PermissionCategorySelector, {
      selected: ["glucose.read"],
      lockedAtoms: ["glucose.readwrite"],
      ...extra,
    });

    await expect.element(page.getByText("Read", { exact: true })).toBeVisible();
    expect(page.getByText(lockReason).elements()).toHaveLength(0);
  });
});
