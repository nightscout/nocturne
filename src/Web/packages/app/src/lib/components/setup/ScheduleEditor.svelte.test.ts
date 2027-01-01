import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import ScheduleEditor from "./ScheduleEditor.svelte";

describe("ScheduleEditor", () => {
  it("renders the label and add button", async () => {
    await render(ScheduleEditor, {
      label: "Basal Rates",
      unit: "U/hr",
      entries: [],
    });

    await expect.element(page.getByText("Basal Rates")).toBeVisible();
    await expect.element(page.getByRole("button", { name: /Add/i })).toBeVisible();
  });

  it("shows empty state message when no entries", async () => {
    await render(ScheduleEditor, {
      label: "Basal Rates",
      unit: "U/hr",
      entries: [],
    });

    await expect.element(page.getByText("No entries yet. Select Add to create one.")).toBeVisible();
  });

  it("renders existing entries with time and value inputs", async () => {
    await render(ScheduleEditor, {
      label: "Basal Rates",
      unit: "U/hr",
      entries: [
        { time: "06:00", value: 0.8 },
        { time: "22:00", value: 0.5 },
      ],
    });

    // Should show the unit label for each entry
    const unit_labels = page.getByText("U/hr");
    await expect.element(unit_labels.first()).toBeVisible();

    // Should not show empty state
    await expect
      .element(page.getByText("No entries yet. Select Add to create one."))
      .not.toBeInTheDocument();
  });

  it("adds a new entry when Add is clicked", async () => {
    await render(ScheduleEditor, {
      label: "Basal Rates",
      unit: "U/hr",
      entries: [],
    });

    await page.getByRole("button", { name: /Add/i }).click();

    // Empty state should disappear
    await expect
      .element(page.getByText("No entries yet. Select Add to create one."))
      .not.toBeInTheDocument();

    // Should now show the unit label
    await expect.element(page.getByText("U/hr")).toBeVisible();
  });

  it("does not show delete button with single entry", async () => {
    await render(ScheduleEditor, {
      label: "Basal Rates",
      unit: "U/hr",
      entries: [{ time: "06:00", value: 0.8 }],
    });

    await expect.element(page.getByText("U/hr")).toBeVisible();
    await expect.element(page.getByRole("button", { name: /^Remove/ })).not.toBeInTheDocument();
  });

  it("removes the entry that its button names", async () => {
    await render(ScheduleEditor, {
      label: "Basal Rates",
      unit: "U/hr",
      entries: [
        { time: "06:00", value: 0.8 },
        { time: "22:00", value: 0.5 },
      ],
    });

    await page.getByRole("button", { name: "Remove the entry from 06:00, Basal Rates" }).click();

    await expect.element(page.getByRole("spinbutton")).toHaveValue(0.5);
  });
});
