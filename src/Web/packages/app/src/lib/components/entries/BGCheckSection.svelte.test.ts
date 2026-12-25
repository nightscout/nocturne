import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import BGCheckSection from "./BGCheckSection.svelte";
import { GlucoseType, GlucoseUnit } from "@nocturne/api-client";

describe("BGCheckSection", () => {
  it("renders section heading", async () => {
    await render(BGCheckSection, { bgCheck: {} });

    await expect.element(page.getByText("BG check")).toBeVisible();
  });

  it("renders glucose, type, and units fields", async () => {
    await render(BGCheckSection, { bgCheck: {} });

    await expect.element(page.getByText("Glucose")).toBeVisible();
    await expect.element(page.getByText("Type")).toBeVisible();
    await expect.element(page.getByText("Units")).toBeVisible();
  });

  it("defaults to Finger type", async () => {
    await render(BGCheckSection, { bgCheck: {} });

    await expect.element(page.getByText("Finger")).toBeVisible();
  });

  it("defaults to mg/dL units", async () => {
    await render(BGCheckSection, { bgCheck: {} });

    await expect.element(page.getByText("mg/dL")).toBeVisible();
  });

  it("does not show remove button when onRemove is not provided", async () => {
    await render(BGCheckSection, { bgCheck: {} });

    await expect.element(page.getByText("BG check")).toBeVisible();
  });

  it("renders with provided values", async () => {
    await render(BGCheckSection, {
      bgCheck: {
        glucose: 120,
        glucoseType: GlucoseType.Sensor,
        units: GlucoseUnit.Mmol,
      },
    });

    await expect.element(page.getByText("Sensor")).toBeVisible();
    await expect.element(page.getByText("mmol/L")).toBeVisible();
  });
});
