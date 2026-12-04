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
const healthWrites = healthReads.map((scope) =>
  scope.replace(".read", ".readwrite")
);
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

const coverage = [
  { scope: "health.read", covers: healthReads },
  {
    scope: "health.readwrite",
    covers: [...healthReads, ...healthWrites, "health.read"],
  },
  { scope: "glucose.readwrite", covers: ["glucose.read"] },
  { scope: "*", covers: requestable.filter((scope) => scope !== "*") },
];

const owner: DirectGrantScopeOptions = {
  delegableScopes: requestable,
  coverage,
};
const caretaker: DirectGrantScopeOptions = {
  delegableScopes: [
    "connectors.read",
    "glucose.read",
    "glucose.readwrite",
    "treatments.read",
    "treatments.readwrite",
  ],
  coverage,
};

const onlyRead = /^\s*Read\s*$/;
const level = (row: string) =>
  page.getByRole("button", { name: row, exact: true });

async function choose(row: string, option: string) {
  await level(row).click();
  await page.getByRole("option", { name: option, exact: true }).click();
}

describe("TokenScopeSelector", () => {
  it("offers the shared category labels, data sources among them", async () => {
    render(TokenScopeSelector, { selected: [], options: owner });

    for (const label of [
      "Blood glucose",
      "Device status",
      "Treatment profile",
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
      await expect
        .element(page.getByText(label, { exact: true }))
        .toBeVisible();
    }
  });

  it("shows each health category at Read when all health data is at Read, and keeps it there", async () => {
    render(TokenScopeSelector, { selected: ["health.read"], options: owner });

    await expect.element(level("Blood glucose")).toHaveTextContent(onlyRead);
    await expect.element(level("Sleep")).toHaveTextContent(onlyRead);
    await expect
      .element(page.getByText("Covered by All health data").first())
      .toBeVisible();

    await level("Blood glucose").click();
    await expect
      .element(page.getByRole("option", { name: "No access" }))
      .toHaveAttribute("data-disabled");
    await expect
      .element(page.getByRole("option", { name: "Read & write" }))
      .not.toHaveAttribute("data-disabled");
  });

  it("locks each health category at Read & write when all health data is at Read & write", async () => {
    render(TokenScopeSelector, {
      selected: ["health.read", "health.readwrite"],
      options: owner,
    });

    await expect
      .element(level("Blood glucose"))
      .toHaveTextContent("Read & write");
    await expect.element(level("Blood glucose")).toBeDisabled();
    await expect.element(level("Food & meals")).toBeDisabled();
    await expect.element(level("Data sources")).toBeEnabled();
  });

  it("reads health read and write alone as all health data at Read & write", async () => {
    render(TokenScopeSelector, {
      selected: ["health.readwrite"],
      options: owner,
    });

    await expect
      .element(level("All health data"))
      .toHaveTextContent("Read & write");
    await expect.element(level("Treatments")).toHaveTextContent("Read & write");
    await expect.element(level("Treatments")).toBeDisabled();
  });

  it("shows each category's own level again when all health data is cleared", async () => {
    render(TokenScopeSelector, {
      selected: ["health.read", "health.readwrite", "glucose.read"],
      options: owner,
    });
    await expect
      .element(level("Blood glucose"))
      .toHaveTextContent("Read & write");

    await choose("All health data", "No access");

    await expect.element(level("Blood glucose")).toHaveTextContent(onlyRead);
    await expect.element(level("Blood glucose")).toBeEnabled();
    await expect.element(level("Sleep")).toHaveTextContent("No access");
  });

  it("locks every row under all permissions", async () => {
    render(TokenScopeSelector, { selected: ["*"], options: owner });

    await expect
      .element(level("Data sources"))
      .toHaveTextContent("Read & write");
    await expect.element(level("Data sources")).toBeDisabled();
    await expect.element(level("All permissions")).toBeEnabled();
  });

  it("disables what the caller's own access does not include and says why", async () => {
    render(TokenScopeSelector, { selected: [], options: caretaker });

    await expect.element(level("Sleep")).toBeDisabled();
    await expect
      .element(level("Sleep"))
      .toHaveAccessibleDescription("You do not have this access.");
    await expect.element(level("All permissions")).toBeDisabled();
    await expect.element(level("Blood glucose")).toBeEnabled();

    await level("Data sources").click();
    const write = page.getByRole("option", { name: /^Read & write/ });
    await expect.element(write).toHaveAttribute("data-disabled");
    await expect
      .element(write)
      .toHaveTextContent("You do not have this access.");
    await expect
      .element(page.getByRole("option", { name: "Read", exact: true }))
      .not.toHaveAttribute("data-disabled");
  });
});
