import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi, beforeEach } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

let insulinsCurrent: unknown[] | undefined = [];

vi.mock("#lib/api/generated/patientRecords.generated.remote.js", () => ({
  getInsulins: () => remoteQuery(() => insulinsCurrent),
}));

import BasalInjectionSection from "./BasalInjectionSection.svelte";
import { words } from "#lib/test-utils/words.js";

const mills = Date.now();

describe("BasalInjectionSection", () => {
  beforeEach(() => {
    insulinsCurrent = [];
  });

  it("labels the insulin picker and prompts for a choice", async () => {
    await render(BasalInjectionSection, { injection: {}, mills, utcOffset: undefined });

    await expect.element(page.getByText("Long-acting injection")).toBeVisible();
    await expect.element(page.getByText("Basal insulin")).toBeVisible();
    await expect.element(page.getByText("Select insulin...")).toBeVisible();
  });

  it("offers only current basal or premix insulins", async () => {
    insulinsCurrent = [
      {
        id: "a",
        name: "Tresiba",
        role: "Basal",
        isCurrent: true,
        insulinCategory: "UltraLongActing",
      },
      { id: "b", name: "Humalog Mix", role: "Both", isCurrent: true, insulinCategory: "Premix" },
      { id: "c", name: "Fiasp", role: "Bolus", isCurrent: true, insulinCategory: "RapidActing" },
      { id: "d", name: "Lantus", role: "Basal", isCurrent: false, insulinCategory: "LongActing" },
    ];
    await render(BasalInjectionSection, { injection: {}, mills, utcOffset: undefined });

    await page.getByText("Select insulin...").click();

    await expect.element(page.getByRole("option", { name: /Tresiba/ })).toBeVisible();
    await expect.element(page.getByRole("option", { name: /Humalog Mix/ })).toBeVisible();
    await expect.element(page.getByRole("option", { name: /Fiasp/ })).not.toBeInTheDocument();
    await expect.element(page.getByRole("option", { name: /Lantus/ })).not.toBeInTheDocument();
  });

  it("offers an insulin that is no longer in use for a day on which it was", async () => {
    insulinsCurrent = [
      { id: "d", name: "Lantus", role: "Basal", isCurrent: false, endDate: "2026-03-10" },
    ];
    await render(BasalInjectionSection, {
      injection: {},
      mills: Date.parse("2026-03-10T12:00:00Z"),
      utcOffset: undefined,
    });

    await page.getByText("Select insulin...").click();
    await expect.element(page.getByRole("option", { name: /Lantus/ })).toBeVisible();
  });

  it("shows the name of a linked insulin that is not in the list", async () => {
    await render(BasalInjectionSection, {
      injection: { insulinContext: { patientInsulinId: "gone", insulinName: "Levemir" } },
      mills,
      utcOffset: undefined,
    });

    await expect.element(page.getByText("Levemir")).toBeVisible();
    await expect
      .element(page.getByText(words("This insulin is not one of your basal insulins")))
      .toBeVisible();
  });

  it("does not call a linked insulin foreign before the insulins are read", async () => {
    insulinsCurrent = undefined;
    await render(BasalInjectionSection, {
      injection: { insulinContext: { patientInsulinId: "a", insulinName: "Tresiba" } },
      mills,
      utcOffset: undefined,
    });

    await expect.element(page.getByText("Tresiba")).toBeVisible();
    await expect
      .element(page.getByText(words("This insulin is not one of your basal insulins")))
      .not.toBeInTheDocument();
  });

  it.each([
    [-420, 1],
    [0, 0],
  ])("finds the day by the offset the injection is sent with, %s", async (utcOffset, offered) => {
    insulinsCurrent = [
      { id: "a", name: "Tresiba", role: "Basal", isCurrent: true },
      { id: "d", name: "Lantus", role: "Basal", isCurrent: false, endDate: "2026-03-10" },
    ];
    await render(BasalInjectionSection, {
      injection: {},
      utcOffset,
      mills: Date.parse("2026-03-11T03:00:00Z"),
    });

    await page.getByText("Select insulin...").click();
    await expect.element(page.getByRole("option", { name: /Tresiba/ })).toBeVisible();
    expect(page.getByRole("option", { name: /Lantus/ }).elements()).toHaveLength(offered);
  });

  it("warns that a premix insulin needs only its basal portion logged", async () => {
    insulinsCurrent = [{ id: "b", name: "Humalog Mix", role: "Both", isCurrent: true }];
    await render(BasalInjectionSection, {
      injection: { insulinContext: { patientInsulinId: "b" } },
      mills,
      utcOffset: undefined,
    });

    await expect.element(page.getByText(words("Log the basal portion only"))).toBeVisible();
  });

  it("asks to confirm a dose above 100 U", async () => {
    await render(BasalInjectionSection, { injection: { units: 150 }, mills, utcOffset: undefined });

    await expect
      .element(page.getByText("Confirm the dose. This dose is higher than typical."))
      .toBeVisible();
  });
});
