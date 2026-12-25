import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";
import type { TherapyReview } from "#lib/api/index.js";

// $state, so a refresh after a conflict re-renders with the profile that arrived.
let reviewState = $state<unknown>(undefined);

const therapy = vi.hoisted(() => ({
  confirm: vi.fn(),
  enter: vi.fn(),
}));
vi.mock("#lib/api/generated/setupTherapies.generated.remote.js", () => ({
  getTherapyReview: () => remoteQuery(() => reviewState),
  confirmTherapySettings: remoteCommand(therapy.confirm),
  enterTherapySettings: remoteCommand(therapy.enter),
}));

const actionTime = vi.hoisted(() => ({ value: undefined as unknown, refresh: vi.fn() }));
vi.mock("#lib/api/generated/setupDevices.generated.remote.js", () => ({
  getInsulinActionTime: () => remoteQuery(() => actionTime.value, { refresh: actionTime.refresh }),
}));

const hubRefresh = vi.hoisted(() => vi.fn());
vi.mock("#lib/api/generated/setupHubs.generated.remote.js", () => ({
  getSetupHub: () => remoteQuery(() => undefined, { refresh: hubRefresh }),
}));

const tenant = vi.hoisted(() => ({
  relationship: {} as { relationship?: string; patientName?: string },
}));
vi.mock("#lib/api/generated/tenantSettings.generated.remote.js", () => ({
  getPatientRelationship: () => remoteQuery(() => tenant.relationship),
}));

vi.mock("#lib/api/generated/profiles.generated.remote.js", () => ({
  editProfile: vi.fn(),
}));

import { InsulinActionTimeSource, TherapyGlucoseField, TherapySource } from "#lib/api/index.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import TherapyPage from "./+page.svelte";

const RULES = [
  { field: TherapyGlucoseField.Sensitivity, glucoseUnits: "mg/dl", below: 8 },
  { field: TherapyGlucoseField.Sensitivity, glucoseUnits: "mmol", above: 25 },
  { field: TherapyGlucoseField.Target, glucoseUnits: "mg/dl", below: 30 },
  { field: TherapyGlucoseField.Target, glucoseUnits: "mmol", above: 25 },
];

function reviewOf(source: TherapySource, extra: Partial<TherapyReview> = {}): TherapyReview {
  if (source === TherapySource.None || source === TherapySource.Unresolved)
    return { source, confirmed: false, wrongUnitRules: RULES };
  return {
    source,
    confirmed: false,
    revision: "shown",
    settings: { profileName: "Default" } as TherapyReview["settings"],
    displayName: "Default",
    basal: { entries: [{ time: "00:00", value: 0.8 }] } as TherapyReview["basal"],
    carbRatio: { entries: [{ time: "00:00", value: 10 }] } as TherapyReview["carbRatio"],
    sensitivity: { entries: [{ time: "00:00", value: 54 }] } as TherapyReview["sensitivity"],
    targetRange: {
      entries: [{ time: "00:00", low: 99, high: 126 }],
    } as TherapyReview["targetRange"],
    wrongUnitRules: RULES,
    ...extra,
  };
}

const section = (title: string) =>
  page
    .getByTestId("therapy-entry")
    .getByRole("heading", { name: title })
    .element()
    .closest(".space-y-4") as HTMLElement;

beforeEach(() => {
  tenant.relationship = { relationship: "Self" };
  glucoseUnits.current = "mmol";
  therapy.confirm.mockReset().mockResolvedValue({});
  therapy.enter.mockReset().mockResolvedValue({});
  hubRefresh.mockReset().mockResolvedValue(undefined);
  actionTime.refresh.mockReset().mockResolvedValue(undefined);
  actionTime.value = {
    source: InsulinActionTimeSource.Unset,
    primaryInsulinName: "Fiasp",
  };
});

// The units persist to localStorage, which later test files in the browser run share.
afterEach(() => {
  glucoseUnits.current = "mg/dl";
});

describe("therapy settings, nothing yet", () => {
  beforeEach(() => {
    reviewState = reviewOf(TherapySource.None);
  });

  it("says what the values feed and that Nocturne never suggests doses", async () => {
    await render(TherapyPage);

    await expect
      .element(
        page.getByText(
          "Enter the values your care team set. Nocturne never suggests or adjusts doses."
        )
      )
      .toBeVisible();
    await expect
      .element(page.getByTestId("therapy-entry"))
      .toMatchTextContent(
        "to estimate insulin on board, carbs on board and where your glucose may be heading. Apps connected to Nocturne may show those estimates."
      );
    await expect.element(page.getByRole("checkbox")).not.toBeInTheDocument();
  });

  it("speaks of a named patient's care team", async () => {
    tenant.relationship = { relationship: "Caregiver", patientName: "Sam" };
    await render(TherapyPage);

    await expect
      .element(
        page.getByText(
          "Enter the values Sam's care team set. Nocturne never suggests or adjusts doses."
        )
      )
      .toBeVisible();
  });

  it("pre-fills nothing, even in a block added later", async () => {
    await render(TherapyPage);
    await expect.element(page.getByTestId("therapy-entry")).toBeVisible();

    await page.getByRole("button", { name: "Add Time Block" }).first().click();

    const values = Array.from(
      page
        .getByTestId("therapy-entry")
        .element()
        .querySelectorAll<HTMLInputElement>("input[type=number]")
    ).map((input) => input.value);
    expect(values).toHaveLength(7);
    expect(values.every((v) => v === "")).toBe(true);
  });

  it("puts the chosen unit beside every sensitivity and target field", async () => {
    await render(TherapyPage);
    await expect.element(page.getByTestId("therapy-entry")).toBeVisible();

    const units = (title: string) =>
      Array.from(section(title).querySelectorAll("[data-testid=field-unit]")).map(
        (u) => u.textContent
      );
    expect(units("Insulin sensitivity")).toEqual(["mmol/L/U"]);
    expect(units("Target range")).toEqual(["mmol/L", "mmol/L"]);
  });

  it("flags a value that reads as the other unit, in mmol/L", async () => {
    await render(TherapyPage);
    const isf = page.getByRole("spinbutton", { name: "Insulin sensitivity from 00:00" });

    await userEvent.fill(isf, "50");
    await userEvent.tab();
    await expect
      .element(
        page.getByText(/This looks like a value in mg\/dL, but these fields are in mmol\/L\./)
      )
      .toBeVisible();

    await userEvent.fill(isf, "3");
    await userEvent.tab();
    await expect.element(page.getByText(/This looks like a value in/)).not.toBeInTheDocument();
  });

  it("flags a value that reads as the other unit, in mg/dL", async () => {
    glucoseUnits.current = "mg/dl";
    await render(TherapyPage);

    await userEvent.fill(page.getByRole("spinbutton", { name: "Low from 00:00" }), "5.5");
    await userEvent.tab();
    await expect
      .element(
        page.getByText(/This looks like a value in mmol\/L, but these fields are in mg\/dL\./)
      )
      .toBeVisible();

    await userEvent.fill(
      page.getByRole("spinbutton", { name: "Insulin sensitivity from 00:00" }),
      "2"
    );
    await userEvent.tab();
    await expect.element(page.getByText(/This looks like a value in/).nth(1)).toBeVisible();
  });

  it("checks each field against its own limit, in mg/dL", async () => {
    glucoseUnits.current = "mg/dl";
    await render(TherapyPage);

    await userEvent.fill(
      page.getByRole("spinbutton", { name: "Insulin sensitivity from 00:00" }),
      "20"
    );
    await userEvent.fill(page.getByRole("spinbutton", { name: "Low from 00:00" }), "8.3");
    await userEvent.tab();

    const looksWrong = /This looks like a value in mmol\/L/;
    await vi.waitFor(() => expect(section("Target range").textContent).toMatch(looksWrong));
    expect(section("Insulin sensitivity").textContent).not.toMatch(looksWrong);
  });

  it("sends the carbs absorbed per hour that was typed", async () => {
    await render(TherapyPage);

    await userEvent.fill(page.getByRole("spinbutton", { name: "Carbs absorbed per hour" }), "30");
    await userEvent.tab();
    await page.getByRole("button", { name: "Save these settings" }).click();

    await expect.poll(() => therapy.enter.mock.calls.length).toBe(1);
    expect(therapy.enter.mock.calls[0][0].carbsHr).toBe(30);
  });

  it("offers the carbs per hour field blank, in g/hr", async () => {
    await render(TherapyPage);

    await expect.element(page.getByLabelText("Carbs absorbed per hour")).toHaveValue(null);
    await expect.element(page.getByText("g/hr", { exact: true })).toBeVisible();
  });

  it("says that anything left out stays unset, and the action time the server resolves", async () => {
    await render(TherapyPage);

    await expect
      .element(page.getByTestId("therapy-defaults"))
      .toMatchTextContent(
        "Anything left out stays unset. Insulin on board and carbs on board show as not known until the settings they need are set. With no insulin sensitivity or no target range, Nocturne cannot calculate a forecast. With no insulin sensitivity, Nocturne does not look for compression lows at times with insulin on board."
      );
    await expect.element(page.getByTestId("action-time")).toHaveAttribute("data-source", "Unset");
    await expect
      .element(page.getByTestId("action-time"))
      .toMatchTextContent(
        "Fiasp has no action time, so Nocturne cannot calculate insulin on board or predictions. Set its action time in Devices."
      );
  });

  it("opens Devices in a new tab, so typed values are kept", async () => {
    await render(TherapyPage);

    const devices = page.getByRole("link", { name: "Open Devices in a new tab" });
    await expect.element(devices).toHaveAttribute("target", "_blank");
    await expect.element(devices).toHaveAttribute("rel", "noopener");
    await expect.element(devices).toHaveAttribute("href", "/setup/devices");
  });

  it("keeps both target fields when a block's low and high are cleared", async () => {
    await render(TherapyPage);
    const low = page.getByRole("spinbutton", { name: "Low from 00:00" });
    const high = page.getByRole("spinbutton", { name: "High from 00:00" });

    await userEvent.fill(low, "5");
    await userEvent.fill(high, "7");
    await userEvent.tab();
    await userEvent.clear(low);
    await userEvent.clear(high);
    await userEvent.tab();

    await expect.element(low).toBeVisible();
    await expect.element(high).toBeVisible();
  });

  it("shows the profile that arrived when saving finds one already there", async () => {
    therapy.enter.mockImplementation(async () => {
      reviewState = reviewOf(TherapySource.Synced, { sourceName: "Loop" });
      throw Object.assign(new Error("A therapy profile already exists."), { status: 409 });
    });
    await render(TherapyPage);

    await userEvent.fill(page.getByRole("spinbutton", { name: "Basal rates from 00:00" }), "0.8");
    await userEvent.tab();
    await page.getByRole("button", { name: "Save these settings" }).click();

    await expect.element(page.getByText("This is what Nocturne received from Loop.")).toBeVisible();
    await expect
      .element(page.getByTestId("therapy-conflict"))
      .toMatchTextContent("so what you typed was not saved. Here is what arrived.");
    await expect.element(page.getByText(/already exists/)).not.toBeInTheDocument();
    expect(hubRefresh).not.toHaveBeenCalled();
    expect(actionTime.refresh).toHaveBeenCalledOnce();
  });

  it("saves what was typed, in the owner's units, blanks left blank", async () => {
    await render(TherapyPage);

    await userEvent.fill(page.getByRole("spinbutton", { name: "Basal rates from 00:00" }), "0.8");
    await userEvent.fill(
      page.getByRole("spinbutton", { name: "Insulin sensitivity from 00:00" }),
      "3"
    );
    await userEvent.tab();
    await page.getByRole("button", { name: "Save these settings" }).click();

    await expect.poll(() => therapy.enter.mock.calls.length).toBe(1);
    expect(therapy.enter).toHaveBeenCalledWith({
      glucoseUnits: "mmol",
      basal: [{ time: "00:00", value: 0.8 }],
      carbRatio: [{ time: "00:00", value: undefined }],
      sensitivity: [{ time: "00:00", value: 3 }],
      targetRange: [{ time: "00:00", low: undefined, high: undefined }],
      carbsHr: undefined,
    });
    await expect.poll(() => hubRefresh.mock.calls.length).toBe(1);
    expect(actionTime.refresh).toHaveBeenCalledOnce();
  });

  it("sends the low as low and the high as high, and a basal rate left blank as unset", async () => {
    await render(TherapyPage);

    await userEvent.fill(page.getByRole("spinbutton", { name: "Low from 00:00" }), "5");
    await userEvent.fill(page.getByRole("spinbutton", { name: "High from 00:00" }), "7");
    await userEvent.tab();
    await page.getByRole("button", { name: "Save these settings" }).click();

    await expect.poll(() => therapy.enter.mock.calls.length).toBe(1);
    expect(therapy.enter).toHaveBeenCalledWith({
      glucoseUnits: "mmol",
      basal: [{ time: "00:00", value: undefined }],
      carbRatio: [{ time: "00:00", value: undefined }],
      sensitivity: [{ time: "00:00", value: undefined }],
      targetRange: [{ time: "00:00", low: 5, high: 7 }],
      carbsHr: undefined,
    });
  });
});

describe("therapy settings, synced from an app", () => {
  beforeEach(() => {
    reviewState = reviewOf(TherapySource.Synced, { sourceName: "Loop" });
  });

  it("shows what arrived from the app, read-only, in the owner's units", async () => {
    await render(TherapyPage);

    await expect.element(page.getByText("This is what Nocturne received from Loop.")).toBeVisible();
    await expect.element(page.getByText("mmol/L/U")).toBeVisible();
    await expect.element(page.getByText("3", { exact: true })).toBeVisible();
    await expect.element(page.getByRole("spinbutton")).not.toBeInTheDocument();
    await expect.element(page.getByRole("button", { name: "Edit" })).not.toBeInTheDocument();
  });

  it("says which action time insulin on board uses for the profile under review", async () => {
    actionTime.value = { source: InsulinActionTimeSource.ExternalProfile, hours: 5 };
    await render(TherapyPage);

    await expect
      .element(page.getByTestId("action-time"))
      .toHaveAttribute("data-source", "ExternalProfile");
    await expect
      .element(page.getByTestId("action-time"))
      .toMatchTextContent(
        "Nocturne uses its action time, 5 hours, for insulin on board and predictions."
      );
  });

  it("confirms a match and returns to the hub", async () => {
    await render(TherapyPage);

    await page.getByRole("button", { name: "This matches my app" }).click();

    await expect.poll(() => therapy.confirm.mock.calls.length).toBe(1);
    expect(therapy.confirm).toHaveBeenCalledWith({ revision: "shown" });
    await expect.poll(() => hubRefresh.mock.calls.length).toBe(1);
  });

  it("shows the new values and confirms nothing when a sync changed them", async () => {
    therapy.confirm.mockImplementation(async () => {
      reviewState = reviewOf(TherapySource.Synced, {
        sourceName: "Loop",
        revision: "synced",
        settings: { profileName: "Night@@@@@1700000000000" } as TherapyReview["settings"],
        displayName: "Night",
      });
      throw Object.assign(new Error("Conflict"), { status: 409 });
    });
    await render(TherapyPage);

    await page.getByRole("button", { name: "This matches my app" }).click();

    await expect
      .element(page.getByTestId("therapy-changed"))
      .toMatchTextContent("nothing was confirmed. Check the values below again.");
    await expect.element(page.getByTestId("therapy-profile-name")).toMatchTextContent(/Night$/);
    expect(hubRefresh).not.toHaveBeenCalled();
  });

  it("names the profile in use when a profile switch replaces the default", async () => {
    reviewState = reviewOf(TherapySource.Synced, { profileInUse: "Sport" });
    await render(TherapyPage);

    await expect.element(page.getByTestId("therapy-profile-name")).toMatchTextContent("Default");
    await expect
      .element(page.getByTestId("therapy-profile-in-use"))
      .toMatchTextContent("the calculations use the profile “Sport” now");
  });

  it("shows no values and no confirmation when the default profile cannot be found", async () => {
    reviewState = reviewOf(TherapySource.Unresolved);
    await render(TherapyPage);

    await expect
      .element(page.getByTestId("therapy-unresolved"))
      .toMatchTextContent("Nocturne cannot find the default profile");
    await expect.element(page.getByRole("button", { name: "Read again" })).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "This matches my app" }))
      .not.toBeInTheDocument();
    await expect.element(page.getByTestId("therapy-entry")).not.toBeInTheDocument();
  });

  it("says that a mismatch is fixed in the app", async () => {
    await render(TherapyPage);

    await page.getByRole("button", { name: "Something does not match" }).click();

    await expect
      .element(page.getByTestId("therapy-mismatch"))
      .toMatchTextContent(
        /change it in Loop\. You cannot change an uploaded profile in Nocturne\./
      );
    await expect
      .element(page.getByTestId("therapy-mismatch"))
      .not.toMatchTextContent(/profile page/);
  });

  it("points a synced profile with no app named to the profile page", async () => {
    reviewState = reviewOf(TherapySource.Synced);
    await render(TherapyPage);

    await page.getByRole("button", { name: "Something does not match" }).click();

    await expect
      .element(page.getByTestId("therapy-mismatch"))
      .toMatchTextContent(
        "If no app sends your settings to Nocturne, copy the profile on the profile page. You can change all values of the copy there."
      );
    await expect
      .element(page.getByTestId("therapy-mismatch").getByRole("link", { name: "profile page" }))
      .toHaveAttribute("href", "/settings/profile");
  });

  it("offers nothing to confirm once confirmed", async () => {
    reviewState = reviewOf(TherapySource.Synced, { sourceName: "Loop", confirmed: true });
    await render(TherapyPage);

    await expect.element(page.getByText("This is what Nocturne received from Loop.")).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "This matches my app" }))
      .not.toBeInTheDocument();
  });
});

describe("therapy settings, imported from Nightscout", () => {
  it("dates the import and nudges a check against the current app or care-team plan", async () => {
    tenant.relationship = { relationship: "Caregiver", patientName: "Sam" };
    reviewState = reviewOf(TherapySource.Imported, { lastUpdated: "2026-03-01T08:00:00Z" });
    await render(TherapyPage);

    await expect
      .element(page.getByText("This is what Nocturne imported from your Nightscout site."))
      .toBeVisible();
    await expect
      .element(page.getByTestId("therapy-last-updated"))
      .toMatchTextContent(/Last updated .*2026/);
    await expect
      .element(page.getByTestId("therapy-review"))
      .toMatchTextContent(
        "Check these against Sam's app today, or the plan Sam's care team gave you."
      );
    await expect.element(page.getByRole("button", { name: "This matches my app" })).toBeVisible();

    await page.getByRole("button", { name: "Something does not match" }).click();
    await expect
      .element(page.getByTestId("therapy-mismatch"))
      .toMatchTextContent(
        "If no app sends Sam's settings to Nocturne, copy the profile on the profile page. You can change all values of the copy there."
      );
  });
});

describe("therapy settings, entered here", () => {
  it("names an entered profile's action time as the profile's, never as a default", async () => {
    tenant.relationship = { relationship: "Caregiver", patientName: "Sam" };
    reviewState = reviewOf(TherapySource.Entered);
    actionTime.value = { source: InsulinActionTimeSource.Profile, hours: 3 };
    await render(TherapyPage);

    await expect
      .element(page.getByTestId("action-time"))
      .toMatchTextContent(
        "Nocturne uses the action time in Sam's profile, 3 hours, for insulin on board and predictions. Once a rapid-acting insulin is set in Devices, its action time is used instead."
      );
  });

  it("keeps the profile wording for a profile an app sent", async () => {
    reviewState = reviewOf(TherapySource.Imported);
    actionTime.value = { source: InsulinActionTimeSource.Profile, hours: 4 };
    await render(TherapyPage);

    await expect
      .element(page.getByTestId("action-time"))
      .toMatchTextContent("Nocturne uses the action time in your profile, 4 hours");
  });

  it("shows the entered values with a way to the profile page and nothing to confirm", async () => {
    reviewState = reviewOf(TherapySource.Entered);
    await render(TherapyPage);

    await expect.element(page.getByText("These are the settings you entered.")).toBeVisible();
    await expect
      .element(page.getByRole("link", { name: /Open the full profile page/ }))
      .toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "This matches my app" }))
      .not.toBeInTheDocument();
  });
});
