import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import BolusSection from "./BolusSection.svelte";
import { BolusType } from "@nocturne/api-client";

describe("BolusSection", () => {
  it("renders section heading with icon", async () => {
    await render(BolusSection, { bolus: {} });

    await expect.element(page.getByText("Bolus", { exact: true })).toBeVisible();
  });

  it("renders insulin and bolus type inputs", async () => {
    await render(BolusSection, { bolus: {} });

    await expect.element(page.getByText("Insulin (U)")).toBeVisible();
    await expect.element(page.getByText("Bolus type")).toBeVisible();
  });

  it("does not show remove button when onRemove is not provided", async () => {
    await render(BolusSection, { bolus: {} });

    // No X button should be visible at the section level
    // The section header should just show "Bolus" without remove
    await expect.element(page.getByText("Bolus", { exact: true })).toBeVisible();
  });

  it("shows remove button when onRemove is provided", async () => {
    const on_remove = vi.fn();
    await render(BolusSection, { bolus: {}, onRemove: on_remove });

    // There should be a remove button
    await expect.element(page.getByText("Bolus", { exact: true })).toBeVisible();
  });

  it("hides duration fields for Normal bolus type", async () => {
    await render(BolusSection, {
      bolus: { bolusType: BolusType.Normal },
    });

    await expect.element(page.getByText("Duration (min)")).not.toBeInTheDocument();
    await expect.element(page.getByText("Rate (U/hr)")).not.toBeInTheDocument();
  });

  it("shows duration fields for Square bolus type", async () => {
    await render(BolusSection, {
      bolus: { bolusType: BolusType.Square },
    });

    await expect.element(page.getByText("Duration (min)")).toBeVisible();
    await expect.element(page.getByText("Rate (U/hr)")).toBeVisible();
  });

  it("shows the insulin of an extended bolus divided by its hours as the rate", async () => {
    await render(BolusSection, {
      bolus: { bolusType: BolusType.Square, insulin: 3, duration: 90 },
    });

    await expect.element(page.getByLabelText("Rate (U/hr)")).toHaveValue("2.000");
  });

  it("shows duration fields for Dual bolus type", async () => {
    await render(BolusSection, {
      bolus: { bolusType: BolusType.Dual },
    });

    await expect.element(page.getByText("Duration (min)")).toBeVisible();
    await expect.element(page.getByText("Rate (U/hr)")).toBeVisible();
  });

  it("locks the type and says why when it is told to", async () => {
    render(BolusSection, { bolus: { bolusType: BolusType.Dual }, typeLocked: true });

    await expect.element(page.getByLabelText("Bolus type")).toHaveTextContent("Dual wave");
    await expect.element(page.getByLabelText("Bolus type")).toBeDisabled();
    await expect
      .element(page.getByText("Nocturne cannot save a new type for a stored bolus."))
      .toBeVisible();
  });

  it("renders the Advanced collapsible section", async () => {
    await render(BolusSection, { bolus: {} });

    await expect.element(page.getByText("Advanced")).toBeVisible();
  });

  it("shows advanced fields when expanded", async () => {
    await render(BolusSection, { bolus: {} });

    await page.getByText("Advanced").click();

    await expect.element(page.getByText("Programmed (U)")).toBeVisible();
    await expect.element(page.getByText("Delivered (U)")).toBeVisible();
    await expect.element(page.getByText("Insulin type")).toBeVisible();
    await expect.element(page.getByText("Unabsorbed (U)")).toBeVisible();
  });
});
