import { describe, expect, it } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { scopeCategories } from "#lib/constants/scope-labels.svelte.js";
import PermissionCategorySelector from "./PermissionCategorySelector.svelte";
import PermissionSummary from "./PermissionSummary.svelte";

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

/** The seeded roles, as the API stores them. */
const administrator = [
  "glucose.readwrite",
  "alerts.readwrite",
  "tenant.settings",
  "roles.manage",
  "audit.read",
];

/** What each row shows, by its name. */
async function shownLevels(): Promise<Record<string, string>> {
  await expect.element(page.getByText("Blood glucose", { exact: true })).toBeVisible();
  const names = scopeCategories()
    .filter((cat) => cat.group !== "oauth")
    .map((cat) => cat.label);
  const triggers = page.getByRole("button").elements();
  expect(triggers).toHaveLength(names.length);
  return Object.fromEntries(names.map((name, i) => [name, triggers[i].textContent!.trim()]));
}

const row = (name: string) =>
  page.getByRole("button").nth(
    scopeCategories()
      .filter((cat) => cat.group !== "oauth")
      .findIndex((cat) => cat.label === name)
  );

describe("PermissionCategorySelector with permissions that cover others", () => {
  it("shows the access that a role holds through another permission, and which one", async () => {
    await render(PermissionCategorySelector, { selected: administrator });

    expect(await shownLevels()).toMatchObject({
      "Blood glucose": "Read & write",
      "Data sources": "Read & write",
      Alerts: "Read & write",
      "Silence alarms": "Full access",
      "Manage members": "No access",
    });
    await expect.element(page.getByText("Covered by Site settings")).toBeVisible();
    await expect.element(page.getByText("Covered by Alerts")).toBeVisible();
    await expect.element(row("Data sources")).toBeDisabled();
    await expect.element(row("Site settings")).toBeEnabled();
  });

  it("shows the highest level on every row of a role with full access", async () => {
    await render(PermissionCategorySelector, { selected: ["*"], readonly: true });

    const levels = Object.values(await shownLevels());
    expect(levels).not.toContain("No access");
    expect((await shownLevels())["Therapy settings"]).toBe("Read & write");
    expect((await shownLevels())["Reports"]).toBe("Read");
  });

  it("gives a covered row its own level back when the other permission is off", async () => {
    await render(PermissionCategorySelector, { selected: ["connectors.read", "tenant.settings"] });
    await expect.element(row("Data sources")).toBeDisabled();

    await row("Site settings").click();
    await page.getByRole("option", { name: "No access", exact: true }).click();

    await expect.element(row("Data sources")).toBeEnabled();
    await expect.element(row("Data sources")).toHaveTextContent(/^\s*Read\s*$/);
  });

  it("reads what the roles give with what it covers", async () => {
    await render(PermissionCategorySelector, {
      selected: ["glucose.read"],
      grantedByRoles: ["glucose.readwrite"],
    });

    await expect.element(page.getByText("Granted by role")).toBeVisible();
    await expect.element(row("Blood glucose")).toBeDisabled();
  });

  it("gives no lock reason for a row that another permission covers", async () => {
    await render(PermissionCategorySelector, {
      selected: ["tenant.settings"],
      lockedAtoms: ["connectors.read", "connectors.readwrite"],
    });

    await expect.element(page.getByText("Covered by Site settings")).toBeVisible();
    expect(page.getByText(lockReason).elements()).toHaveLength(0);
  });

  it("agrees with the summary on every row", async () => {
    const editor = await render(PermissionCategorySelector, { selected: administrator });
    const held = Object.entries(await shownLevels()).filter(([, level]) => level !== "No access");
    await editor.unmount();

    await render(PermissionSummary, { permissions: administrator });
    await expect.element(page.getByText("Blood glucose", { exact: true })).toBeVisible();
    for (const [name, level] of held)
      expect(page.getByText(name, { exact: true }).element().parentElement).toHaveTextContent(
        new RegExp(`^${name}\\s*${level}$`)
      );
  });
});
