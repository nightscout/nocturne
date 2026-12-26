import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { afterEach, describe, it, expect, beforeEach, vi } from "vitest";
import { page as pageState } from "$app/state";
import type { TenantAlertSettingsResponse } from "@nocturne/api-client";

// The page seeds its form from the generated remote query; the mock resolves
// synchronously so `current` is populated on first render.
let settings: TenantAlertSettingsResponse = {
  dndManualActive: false,
  dndScheduleEnabled: false,
} as TenantAlertSettingsResponse;

let updateImpl: (request: unknown) => Promise<TenantAlertSettingsResponse>;

vi.mock("#lib/api/generated/tenantAlertSettings.generated.remote.js", () => ({
  // A refresh reads `settings` again and shows what it then holds.
  get: () => remoteQuery(() => settings, { refresh: () => {} }),
  update: (request: unknown) => updateImpl(request),
}));

import DndPage from "./+page.svelte";

const saveButton = () => page.getByRole("button", { name: "Save" });
const accessDenied = () => page.getByText("Access denied");

describe("alerts/dnd page", () => {
  beforeEach(() => {
    pageState.data = {};
    settings = { dndManualActive: false, dndScheduleEnabled: false } as TenantAlertSettingsResponse;
    updateImpl = () => Promise.resolve(settings);
  });

  it("shows the access-denied card for a member without alerts.readwrite", async () => {
    pageState.data = { effectivePermissions: ["alerts.read"] };

    await render(DndPage, {});

    await expect.element(accessDenied()).toBeVisible();
    await expect.element(saveButton()).not.toBeInTheDocument();
  });

  it("shows the settings form for a member holding alerts.readwrite", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };

    await render(DndPage, {});

    await expect.element(saveButton()).toBeVisible();
    await expect.element(page.getByText("Do not disturb is currently")).toBeVisible();
    await expect.element(accessDenied()).not.toBeInTheDocument();
  });

  it("says the schedule is on now while its window is in effect", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
    settings = { dndManualActive: false, dndScheduleEnabled: true, dndScheduleActiveNow: true };

    await render(DndPage, {});

    await expect.element(page.getByText("Scheduled, on now")).toBeVisible();
  });

  it("says only Scheduled while the window is configured but not in effect", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
    settings = { dndManualActive: false, dndScheduleEnabled: true, dndScheduleActiveNow: false };

    await render(DndPage, {});

    await expect.element(page.getByText("Scheduled", { exact: true })).toBeVisible();
    await expect.element(page.getByText("Scheduled, on now")).not.toBeInTheDocument();
  });

  it("shows no schedule status when none is configured", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };

    await render(DndPage, {});

    await expect.element(saveButton()).toBeVisible();
    await expect.element(page.getByText("Scheduled", { exact: true })).not.toBeInTheDocument();
  });

  it("shows the server's reason when the save is refused", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
    // A rejected generated remote function is SvelteKit's `HttpError`: a plain
    // `{ status, body }` with no `Error` in its prototype chain.
    updateImpl = () =>
      Promise.reject({
        status: 400,
        body: { message: "The schedule must end after it starts." },
      });

    await render(DndPage, {});
    await saveButton().click();

    await expect.element(page.getByText("The schedule must end after it starts.")).toBeVisible();
  });

  it("keeps a server fault behind the page's own wording", async () => {
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
    updateImpl = () =>
      Promise.reject({
        status: 500,
        body: { message: "npgsql: connection reset" },
      });

    await render(DndPage, {});
    await saveButton().click();

    await expect.element(page.getByText("Failed to save DND settings")).toBeVisible();
    await expect.element(page.getByText("npgsql: connection reset")).not.toBeInTheDocument();
  });

  describe("for a person in New York", () => {
    const expiry = () => page.getByLabelText("Auto-expire (optional)");
    const from = () => page.getByLabelText("From");
    const to = () => page.getByLabelText("To", { exact: true });

    beforeEach(async () => {
      await cdp().send("Emulation.setTimezoneOverride", { timezoneId: "America/New_York" });
      pageState.data = { effectivePermissions: ["alerts.readwrite"] };
      settings = {
        dndManualActive: true,
        dndManualUntil: "2026-12-24T02:30:00Z",
        dndScheduleEnabled: true,
        dndScheduleActiveNow: false,
        dndScheduleStart: "22:00",
        dndScheduleEnd: "06:00",
      };
    });

    afterEach(() => cdp().send("Emulation.setTimezoneOverride", { timezoneId: "" }));

    it("shows the end in local time and saves what is entered: the end as an instant, the quiet hours as typed", async () => {
      const update = vi.fn((_request: unknown) => Promise.resolve(settings));
      updateImpl = update;

      await render(DndPage, {});
      await expect.element(expiry()).toHaveValue("2026-12-23T21:30");
      await expiry().fill("2026-12-24T07:15");
      await from().fill("21:45");
      await to().fill("07:30");
      await saveButton().click();

      await vi.waitFor(() => expect(update).toHaveBeenCalledOnce());
      expect(update.mock.calls[0][0]).toEqual({
        dndManualActive: true,
        dndManualUntil: "2026-12-24T12:15:00.000Z",
        dndScheduleEnabled: true,
        dndScheduleStart: "21:45",
        dndScheduleEnd: "07:30",
      });
    });

    it("keeps unsaved changes when the settings are read again on return to the page", async () => {
      await render(DndPage, {});
      await expiry().fill("2026-12-24T07:15");
      await from().fill("21:45");

      settings = { ...settings, dndScheduleActiveNow: true };
      document.dispatchEvent(new Event("visibilitychange"));

      await expect.element(page.getByText("Scheduled, on now")).toBeVisible();
      await expect.element(expiry()).toHaveValue("2026-12-24T07:15");
      await expect.element(from()).toHaveValue("21:45");
    });
  });
});
