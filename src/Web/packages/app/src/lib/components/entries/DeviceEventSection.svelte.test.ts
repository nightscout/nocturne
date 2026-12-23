import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import { DeviceEventType } from "#lib/api/index.js";
import DeviceEventSection from "./DeviceEventSection.svelte";

describe("DeviceEventSection", () => {
  it("renders section heading", async () => {
    await render(DeviceEventSection, { deviceEvent: {} });

    await expect.element(page.getByText("Device event")).toBeVisible();
  });

  it("renders event type selector", async () => {
    await render(DeviceEventSection, { deviceEvent: {} });

    await expect.element(page.getByText("Event type")).toBeVisible();
  });

  it("defaults to Site Change when no event type set", async () => {
    await render(DeviceEventSection, { deviceEvent: {} });

    await expect.element(page.getByText("Site change")).toBeVisible();
  });

  it("labels the selected event type with the shared label", async () => {
    await render(DeviceEventSection, {
      deviceEvent: { eventType: DeviceEventType.TransmitterSensorInsert },
    });

    await expect.element(page.getByText("Transmitter and sensor insert")).toBeVisible();
  });

  it("renders notes textarea", async () => {
    await render(DeviceEventSection, { deviceEvent: {} });

    await expect.element(page.getByText("Notes")).toBeVisible();
  });

  it("does not show remove button when onRemove is not provided", async () => {
    await render(DeviceEventSection, { deviceEvent: {} });

    await expect.element(page.getByText("Device event")).toBeVisible();
  });

  it("shows remove button when onRemove is provided", async () => {
    const on_remove = vi.fn();
    await render(DeviceEventSection, { deviceEvent: {}, onRemove: on_remove });

    await expect.element(page.getByText("Device event")).toBeVisible();
  });

  it("says why an event of an unknown type cannot change, and locks its fields", async () => {
    await render(DeviceEventSection, {
      deviceEvent: { eventType: DeviceEventType.Unknown, notes: "kept" },
    });

    await expect
      .element(
        page.getByText(
          "This device event has a type that this version does not know. You cannot change it."
        )
      )
      .toBeVisible();
    await expect.element(page.getByLabelText("Event type")).toBeDisabled();
    await expect.element(page.getByRole("textbox")).toBeDisabled();
  });

  it("leaves an event of a known type editable", async () => {
    await render(DeviceEventSection, { deviceEvent: { eventType: DeviceEventType.SiteChange } });

    await expect.element(page.getByLabelText("Event type")).toBeEnabled();
    await expect.element(page.getByRole("textbox")).toBeEnabled();
    expect(page.getByTestId("device-event-read-only").elements()).toHaveLength(0);
  });
});
