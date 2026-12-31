import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import type { DirectGrantScopeOptions } from "@nocturne/api-client";
import TokenScopeSelector from "./TokenScopeSelector.svelte";

const healthReads = [
  "glucose.read",
  "treatments.read",
  "devices.read",
  "therapy.read",
  "heartrate.read",
  "stepcount.read",
  "sleep.read",
  "food.read",
];
const healthWrites = healthReads.map((scope) => scope.replace(".read", ".readwrite"));
const requestable = [
  ...healthReads,
  ...healthWrites,
  "connectors.read",
  "connectors.readwrite",
  "alerts.read",
  "alerts.readwrite",
  "alerts.acknowledge",
  "reports.read",
  "goals.write",
  "settings.admin",
  "identity.read",
  "sharing.readwrite",
  "health.read",
  "health.readwrite",
  "*",
];

const owner: DirectGrantScopeOptions = {
  delegableScopes: requestable,
};
const caretaker: DirectGrantScopeOptions = {
  delegableScopes: [
    "connectors.read",
    "glucose.read",
    "glucose.readwrite",
    "treatments.read",
    "treatments.readwrite",
  ],
};

const onlyRead = /^\s*Read\s*$/;
const level = (row: string) => page.getByRole("button", { name: row, exact: true });

async function choose(row: string, option: string) {
  await level(row).click();
  await page.getByRole("option", { name: option, exact: true }).click();
}

describe("TokenScopeSelector", () => {
  it("has All permissions as the last row, where the setup guide says it is", async () => {
    await render(TokenScopeSelector, { selected: [], options: owner });

    await expect.element(level("All permissions")).toBeVisible();
    expect(page.getByRole("button").elements().at(-1)).toBe(level("All permissions").element());
  });

  it("offers the shared category labels, data sources among them", async () => {
    await render(TokenScopeSelector, { selected: [], options: owner });

    for (const label of [
      "Blood glucose",
      "Device status",
      "Therapy settings",
      "Data sources",
      "Alerts",
      "Silence alarms",
      "Reports",
      "Propose goals",
      "Nightscout settings",
      "Identity",
      "Sharing",
      "All health data",
      "All permissions",
    ]) {
      await expect.element(page.getByText(label, { exact: true })).toBeVisible();
    }
  });

  it("shows each health category at Read when all health data is at Read, and keeps it there", async () => {
    await render(TokenScopeSelector, { selected: ["health.read"], options: owner });

    await expect.element(level("Blood glucose")).toMatchTextContent(onlyRead);
    await expect.element(level("Sleep")).toMatchTextContent(onlyRead);
    await expect.element(page.getByText("Covered by All health data").first()).toBeVisible();

    await level("Blood glucose").click();
    await expect
      .element(page.getByRole("option", { name: "No access" }))
      .toHaveAttribute("data-disabled");
    await expect
      .element(page.getByRole("option", { name: "Read & write" }))
      .not.toHaveAttribute("data-disabled");
  });

  it("locks each health category at Read & write when all health data is at Read & write", async () => {
    await render(TokenScopeSelector, {
      selected: ["health.read", "health.readwrite"],
      options: owner,
    });

    await expect.element(level("Blood glucose")).toMatchTextContent("Read & write");
    await expect.element(level("Blood glucose")).toBeDisabled();
    await expect.element(level("Food & meals")).toBeDisabled();
    await expect.element(level("Data sources")).toBeEnabled();
  });

  it("reads health read and write alone as all health data at Read & write", async () => {
    await render(TokenScopeSelector, {
      selected: ["health.readwrite"],
      options: owner,
    });

    await expect.element(level("All health data")).toMatchTextContent("Read & write");
    await expect.element(level("Treatments")).toMatchTextContent("Read & write");
    await expect.element(level("Treatments")).toBeDisabled();
  });

  it("shows each category's own level again when all health data is cleared", async () => {
    await render(TokenScopeSelector, {
      selected: ["health.read", "health.readwrite", "glucose.read"],
      options: owner,
    });
    await expect.element(level("Blood glucose")).toMatchTextContent("Read & write");

    await choose("All health data", "No access");

    await expect.element(level("Blood glucose")).toMatchTextContent(onlyRead);
    await expect.element(level("Blood glucose")).toBeEnabled();
    await expect.element(level("Sleep")).toMatchTextContent("No access");
  });

  it("locks every row under all permissions", async () => {
    await render(TokenScopeSelector, { selected: ["*"], options: owner });

    await expect.element(level("Data sources")).toMatchTextContent("Read & write");
    await expect.element(level("Data sources")).toBeDisabled();
    await expect.element(level("All permissions")).toBeEnabled();
  });

  it("disables what the caller's own access does not include and says why", async () => {
    await render(TokenScopeSelector, { selected: [], options: caretaker });

    await expect.element(level("Sleep")).toBeDisabled();
    await expect
      .element(level("Sleep"))
      .toHaveAccessibleDescription("You do not have this access.");
    await expect.element(level("All permissions")).toBeDisabled();
    await expect.element(level("Blood glucose")).toBeEnabled();

    await level("Data sources").click();
    const write = page.getByRole("option", { name: /^Read & write/ });
    await expect.element(write).toHaveAttribute("data-disabled");
    await expect.element(write).toMatchTextContent("You do not have this access.");
    await expect
      .element(page.getByRole("option", { name: "Read", exact: true }))
      .not.toHaveAttribute("data-disabled");
  });
});
