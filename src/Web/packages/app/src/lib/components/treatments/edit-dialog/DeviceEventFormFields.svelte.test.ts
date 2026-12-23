import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import { DeviceEventType } from "#lib/api/index.js";
import DeviceEventFormFields from "./DeviceEventFormFields.svelte";

describe("DeviceEventFormFields", () => {
  it("says why an event of an unknown type cannot change, and locks its fields", async () => {
    await render(DeviceEventFormFields, {
      form: { eventType: DeviceEventType.Unknown, notes: "kept" },
    });

    await expect
      .element(
        page.getByText(
          "This device event has a type that this version does not know. You cannot change it."
        )
      )
      .toBeVisible();
    await expect.element(page.getByRole("combobox")).toBeDisabled();
    await expect.element(page.getByRole("textbox")).toBeDisabled();
  });

  it("leaves an event of a known type editable", async () => {
    await render(DeviceEventFormFields, {
      form: { eventType: DeviceEventType.SiteChange, notes: "" },
    });

    await expect.element(page.getByRole("combobox")).toBeEnabled();
    await expect.element(page.getByRole("textbox")).toBeEnabled();
    expect(page.getByTestId("device-event-read-only").elements()).toHaveLength(0);
  });
});
