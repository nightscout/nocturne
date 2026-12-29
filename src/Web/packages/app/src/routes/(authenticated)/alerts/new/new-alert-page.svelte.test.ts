import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { AlertReplayEventKind, type AlertFiringSearchResult } from "@nocturne/api-client";
import { ALERT_PRESETS } from "#lib/test-stubs/alert-presets.js";
import {
  ALERT_SETTING_OPTIONS,
  TIGHT_ALERT_SETTING_OPTIONS,
} from "#lib/test-stubs/alert-setting-options.js";
import { deferredQuery, remoteCommand, remoteQuery } from "#lib/test-stubs/remote-resource.js";

const calls = vi.hoisted(() => ({
  created: [] as unknown[],
  searched: [] as unknown[],
  tested: [] as unknown[],
  replayed: [] as unknown[],
  createError: null as unknown,
  dryRun: { success: true } as unknown,
  search: null as unknown,
  trackers: [] as unknown[],
  /** Answers the read of the trackers in place of `trackers`, for one that is late. */
  trackersQuery: null as unknown,
  opposites: [] as unknown[],
  opposite: (_condition: unknown): Promise<unknown> => Promise.reject(new Error("not set")),
}));

const closesAbove = (value: number) => ({
  condition: { type: "threshold", threshold: { operator: ">", value } },
});

let settingOptions = ALERT_SETTING_OPTIONS;

vi.mock("#lib/api/generated/alertRules.generated.remote.js", () => ({
  getRules: () => remoteQuery(() => []),
  classifyForecastUse: remoteCommand(() => Promise.resolve({ forecastUse: "none" })),
  classifyRelayChannelRequirement: remoteCommand(() => Promise.resolve({ requirement: "none" })),
  getPresets: () => remoteQuery(() => ALERT_PRESETS),
  getSettingOptions: () => remoteQuery(() => settingOptions),
  suggestAutoResolve: remoteCommand((request: unknown) => {
    const condition: unknown = Reflect.get(Object(request), "condition");
    calls.opposites.push(condition);
    return calls.opposite(condition);
  }),
  createRule: remoteCommand((body: unknown) => {
    calls.created.push(body);
    return calls.createError
      ? Promise.reject(calls.createError)
      : Promise.resolve({ id: "new-id" });
  }),
  testFireDryRun: remoteCommand((body: unknown) => {
    calls.tested.push(body);
    return Promise.resolve(calls.dryRun);
  }),
  getInAppRecipients: () => remoteQuery(() => []),
  keepChannel: remoteCommand(() => Promise.reject(new Error("not under test"))),
}));

vi.mock("#lib/api/generated/alertReplays.generated.remote.js", () => ({
  replay: remoteCommand(() => Promise.reject(new Error("not under test"))),
  replayDryRun: remoteCommand((request: unknown) => {
    calls.replayed.push(request);
    return Promise.reject(new Error("not under test"));
  }),
  findFirings: remoteCommand((request: unknown) => {
    calls.searched.push(request);
    return Promise.resolve(calls.search);
  }),
}));

vi.mock("#lib/api/generated/linkedPlatforms.generated.remote.js", () => ({
  getLinkedPlatforms: () => remoteQuery(() => ({ platforms: [] })),
}));

vi.mock("#lib/api/generated/systems.generated.remote.js", () => ({
  getChannelStatuses: () =>
    remoteQuery(() => ({
      channels: [{ channelType: "in_app", offered: true, deliversWhileClosed: false }],
    })),
}));

vi.mock("#lib/api/generated/clientDevices.generated.remote.js", () => ({
  getCapabilityCatalog: () => remoteQuery(() => ({ capabilities: [] })),
}));

vi.mock("#lib/api/generated/trackers.generated.remote.js", () => ({
  getDefinitions: () => calls.trackersQuery ?? remoteQuery(() => calls.trackers),
}));

// The chart draws the glucose of the time it is given; the wizard is what is under test.
vi.mock("#lib/components/alerts/wizard/FiringChart.svelte", async () => ({
  default: (await import("#lib/test-stubs/Empty.test-stub.svelte")).default,
}));

import { tryToLeave } from "#lib/test-stubs/app-navigation.js";
import NewAlertPage from "./+page.svelte";

const noFirings: AlertFiringSearchResult = {
  searchedFrom: "2026-04-14T12:00:00Z",
  searchedTo: "2026-04-28T12:00:00Z",
  hasReadings: true,
  total: 0,
  firings: [],
};

const next = () => page.getByRole("button", { name: "Next" });

async function toCheckStep() {
  await page.getByTestId("alert-type-low").click();
  await next().click();
  await next().click();
}

async function setAdvanced() {
  await page.getByTestId("alert-type-low").click();
  await page.getByRole("button", { name: "Advanced" }).click();
  await page.getByTestId("alert-on-unknown-met").click();
  await page.getByLabelText("Minutes until a glucose reading counts as missing").fill("20");
}

describe("new alert wizard", () => {
  beforeEach(async () => {
    await page.viewport(1280, 900);
    pageState.data = { effectivePermissions: ["alerts.readwrite"] };
    pageState.state = {};
    settingOptions = ALERT_SETTING_OPTIONS;
    calls.created.length = 0;
    calls.opposites.length = 0;
    calls.searched.length = 0;
    calls.tested.length = 0;
    calls.replayed.length = 0;
    calls.createError = null;
    calls.dryRun = { success: true };
    calls.search = noFirings;
    calls.trackers = [];
    calls.trackersQuery = null;
    calls.opposite = () => Promise.resolve(closesAbove(70));
  });

  it("builds a sensor alert on the sensor tracker", async () => {
    calls.trackers = [
      {
        id: "11111111-1111-1111-1111-111111111111",
        name: "Dexcom G7",
        category: "Sensor",
        mode: "Duration",
        lifespanHours: 240,
      },
    ];
    await render(NewAlertPage, {});

    await page.getByRole("button", { name: "More alert types" }).click();
    await page.getByTestId("alert-type-sensor_change_due").click();

    await expect
      .element(page.getByLabelText("Alert when the sensor is this old, or older"))
      .toHaveValue(10);
    await expect
      .element(page.getByTestId("alert-tracker-source"))
      .toMatchTextContent(
        "Nocturne reads the age from the tracker Dexcom G7. The tracker lasts 10 days."
      );

    await page.getByLabelText("Alert when the sensor is this old, or older").fill("9");
    await next().click();
    await next().click();

    await expect.poll(() => calls.searched).toHaveLength(1);
    expect(calls.searched[0]).toMatchObject({
      rule: {
        name: "Dexcom G7 change due: 9 days",
        conditionType: "tracker_age",
        conditionParams: JSON.stringify({
          schema_version: 2,
          tracker_definition_id: "11111111-1111-1111-1111-111111111111",
          operator: ">=",
          minutes: 9 * 24 * 60,
        }),
      },
    });
  });

  it("keeps an age the person set when the trackers load after it", async () => {
    const late = deferredQuery<unknown[]>();
    calls.trackersQuery = late.query;
    await render(NewAlertPage, {});

    await page.getByRole("button", { name: "More alert types" }).click();
    await page.getByTestId("alert-type-sensor_change_due").click();
    const age = page.getByLabelText("Alert when the sensor is this old, or older");
    await age.fill("8");
    late.settle([
      {
        id: "11111111-1111-1111-1111-111111111111",
        name: "Dexcom G7",
        category: "Sensor",
        mode: "Duration",
        lifespanHours: 240,
      },
    ]);
    await next().click();
    await next().click();

    await expect.poll(() => calls.searched).toHaveLength(1);
    expect(calls.searched[0]).toMatchObject({
      rule: {
        conditionType: "sensor_age",
        conditionParams: JSON.stringify({ schema_version: 2, operator: ">=", minutes: 11520 }),
      },
    });
  });

  it("says when there is no sensor tracker and uses the uploader's sensor start", async () => {
    await render(NewAlertPage, {});

    await page.getByRole("button", { name: "More alert types" }).click();
    await page.getByTestId("alert-type-sensor_change_due").click();

    await expect
      .element(page.getByTestId("alert-no-tracker"))
      .toMatchTextContent("There is no tracker for the sensor.");
    await expect.element(page.getByRole("link", { name: "Open Trackers" })).toBeVisible();
  });

  it("starts by asking what the alert is for", async () => {
    await render(NewAlertPage, {});

    await expect
      .element(page.getByRole("heading", { name: "What is the alert for?" }))
      .toBeVisible();
    await expect.element(page.getByTestId("alert-type-urgent_low")).toBeVisible();
    await expect.element(next()).not.toBeInTheDocument();
  });

  it("goes to the settings of the type that was chosen", async () => {
    await render(NewAlertPage, {});

    await page.getByTestId("alert-type-high").click();

    await expect.element(page.getByRole("heading", { name: "When does it alert?" })).toBeVisible();
    await expect.element(page.getByLabelText("Alert when glucose is above")).toHaveValue(250);
  });

  it("does not go on while the level is empty, and says why", async () => {
    await render(NewAlertPage, {});

    await page.getByTestId("alert-type-low").click();
    await page.getByLabelText("Alert when glucose is below").fill("");

    await expect.element(next()).toBeDisabled();
    await expect
      .element(page.getByText("Enter a glucose level between 40 and 400 mg/dL."))
      .toBeVisible();
  });

  it("does not go on with no place for the alert to go, and says why", async () => {
    await render(NewAlertPage, {});

    await page.getByTestId("alert-type-low").click();
    await next().click();
    await page.getByRole("button", { name: "Remove channel" }).click();

    await expect
      .element(page.getByText("Add at least one place for the alert to go."))
      .toBeVisible();
    await expect.element(next()).toBeDisabled();
  });

  it("warns that an alert shown only in Nocturne cannot wake anyone", async () => {
    await render(NewAlertPage, {});

    await page.getByTestId("alert-type-low").click();
    await next().click();

    await expect.element(page.getByTestId("alert-open-only")).toBeVisible();
  });

  it("checks the alert against recent data when it reaches the last step", async () => {
    calls.search = {
      ...noFirings,
      total: 3,
      firings: [
        { at: "2026-04-28T03:20:00Z", kind: AlertReplayEventKind.Fired },
        { at: "2026-04-26T02:05:00Z", kind: AlertReplayEventKind.Fired },
        { at: "2026-04-20T23:40:00Z", kind: AlertReplayEventKind.Fired },
      ],
    } satisfies AlertFiringSearchResult;
    await render(NewAlertPage, {});

    await toCheckStep();

    await expect
      .element(page.getByTestId("alert-history-count"))
      .toMatchTextContent("This alert would have started 3 times in the last 14 days.");
    expect(calls.searched).toHaveLength(1);
    expect(calls.searched[0]).toMatchObject({
      rule: {
        name: "Low: below 70 mg/dL",
        conditionType: "threshold",
        conditionParams: JSON.stringify({ schema_version: 2, operator: "<", value: 70 }),
      },
    });
  });

  describe("for a person in New York", () => {
    beforeEach(() =>
      cdp().send("Emulation.setTimezoneOverride", { timezoneId: "America/New_York" })
    );
    afterEach(() => cdp().send("Emulation.setTimezoneOverride", { timezoneId: "" }));

    it("replays the local day of a time the alert would have started", async () => {
      calls.search = {
        ...noFirings,
        total: 1,
        firings: [{ at: "2026-04-28T03:20:00Z", kind: AlertReplayEventKind.Fired }],
      } satisfies AlertFiringSearchResult;
      await render(NewAlertPage, {});

      await toCheckStep();
      await page.getByRole("button", { name: "Replay this day" }).click();

      await expect.poll(() => calls.replayed).toHaveLength(1);
      expect(calls.replayed[0]).toMatchObject({ date: "2026-04-27" });
    });
  });

  it("says so when the alert would not have started", async () => {
    await render(NewAlertPage, {});

    await toCheckStep();

    await expect
      .element(page.getByTestId("alert-history-none"))
      .toMatchTextContent("This alert would not have started in the last 14 days.");
  });

  it("sends a test alert to the places chosen, under the alert's name", async () => {
    await render(NewAlertPage, {});

    await toCheckStep();
    await page.getByRole("button", { name: "Send a test alert" }).click();

    await expect
      .element(page.getByText("Test alert sent. Make sure that it arrived."))
      .toBeVisible();
    expect(calls.tested[0]).toMatchObject({
      name: "Low: below 70 mg/dL",
      channels: [{ channelType: "in_app" }],
    });
  });

  it("states each channel that did not get the test, and does not say the test arrived", async () => {
    calls.dryRun = {
      notSent: [
        { index: 0, channelType: "in_app", state: "no_recipient" },
        { index: 1, channelType: "webhook", state: "stopped" },
      ],
    };
    await render(NewAlertPage, {});

    await toCheckStep();
    await page.getByRole("button", { name: "Send a test alert" }).click();

    await expect
      .element(
        page.getByText(
          "In-app (channel 1) did not get the test alert. This channel has no recipient."
        )
      )
      .toBeVisible();
    await expect
      .element(
        page.getByText("Webhook (channel 2) did not get the test alert. This channel has stopped.")
      )
      .toBeVisible();
    await expect
      .element(page.getByText("The test alert did not go to every channel."))
      .toBeVisible();
    expect(page.getByText("Test alert sent. Make sure that it arrived.").elements()).toHaveLength(
      0
    );
  });

  it("states a channel it cannot word, and does not say the test arrived", async () => {
    calls.dryRun = { notSent: [{ index: 0, channelType: "carrier_pigeon", state: "grounded" }] };
    await render(NewAlertPage, {});

    await toCheckStep();
    await page.getByRole("button", { name: "Send a test alert" }).click();

    await expect.element(page.getByText("A channel did not get the test alert.")).toBeVisible();
    await expect
      .element(page.getByText("The test alert did not go to every channel."))
      .toBeVisible();
    expect(page.getByText("Test alert sent. Make sure that it arrived.").elements()).toHaveLength(
      0
    );
  });

  it("states a state it cannot word under the channel's name", async () => {
    calls.dryRun = { notSent: [{ index: 0, channelType: "in_app", state: "grounded" }] };
    await render(NewAlertPage, {});

    await toCheckStep();
    await page.getByRole("button", { name: "Send a test alert" }).click();

    await expect
      .element(page.getByText("In-app (channel 1) did not get the test alert.", { exact: true }))
      .toBeVisible();
  });

  it("lists nothing when every channel would send the test", async () => {
    calls.dryRun = { notSent: [] };
    await render(NewAlertPage, {});

    await toCheckStep();
    await page.getByRole("button", { name: "Send a test alert" }).click();

    await expect
      .element(page.getByText("Test alert sent. Make sure that it arrived."))
      .toBeVisible();
    expect(page.getByTestId("alert-test-not-sent").elements()).toHaveLength(0);
  });

  it("states no channel state for the channel a new alert starts with", async () => {
    await render(NewAlertPage, {});

    await page.getByTestId("alert-type-low").click();
    await next().click();
    await expect.element(page.getByText("In-app", { exact: true })).toBeVisible();

    expect(page.getByTestId("channel-state").elements()).toHaveLength(0);
  });

  it("asks before it loses an alert, and lets the person go once the alert exists", async () => {
    await render(NewAlertPage, {});
    expect(tryToLeave("/")).toBe(false);

    await page.getByTestId("alert-type-low").click();
    expect(tryToLeave("/")).toBe(true);
    await page.getByRole("alertdialog").getByRole("button", { name: "Stay" }).click();

    await next().click();
    await next().click();
    await page.getByRole("button", { name: "Create alert" }).click();
    await expect.poll(() => calls.created).toHaveLength(1);
    await expect.poll(() => tryToLeave("/alerts")).toBe(false);
  });

  it("creates the alert under the suggested name", async () => {
    await render(NewAlertPage, {});

    await toCheckStep();
    await page.getByRole("button", { name: "Create alert" }).click();

    await expect.poll(() => calls.created).toHaveLength(1);
    expect(calls.created[0]).toMatchObject({
      name: "Low: below 70 mg/dL",
      preset: "low",
      severity: "warning",
      conditionType: "threshold",
      conditionParams: { schema_version: 2, operator: "<", value: 70 },
      isEnabled: true,
      autoResolveEnabled: true,
      autoResolveParams: {
        schema_version: 2,
        type: "threshold",
        threshold: { operator: ">", value: 70 },
      },
    });
    expect(calls.opposites.at(-1)).toMatchObject({
      type: "composite",
      composite: { conditions: [{ type: "threshold", threshold: { operator: "<", value: 70 } }] },
    });
  });

  it("creates an urgent low as a critical alert", async () => {
    await render(NewAlertPage, {});

    await page.getByTestId("alert-type-urgent_low").click();
    await next().click();
    await next().click();
    await page.getByRole("button", { name: "Create alert" }).click();

    await expect.poll(() => calls.created).toHaveLength(1);
    expect(calls.created[0]).toMatchObject({ preset: "urgent_low", severity: "critical" });
  });

  it("waits for the closing condition of its type before it creates the alert", async () => {
    let answer: (closing: unknown) => void = () => {};
    calls.opposite = () => new Promise((resolve) => (answer = resolve));
    await render(NewAlertPage, {});

    await toCheckStep();
    await page.getByRole("button", { name: "Create alert" }).click();
    answer(closesAbove(70));

    await expect.poll(() => calls.created).toHaveLength(1);
    expect(calls.created[0]).toMatchObject({
      autoResolveEnabled: true,
      autoResolveParams: { type: "threshold", threshold: { operator: ">", value: 70 } },
    });
  });

  it("does not show the closing condition of a level the person has changed since", async () => {
    const answers: ((closing: unknown) => void)[] = [];
    calls.opposite = () => new Promise((resolve) => answers.push(resolve));
    const closing = page.getByTestId("alert-auto-resolve");
    await render(NewAlertPage, {});

    await toCheckStep();
    await expect.poll(() => answers).toHaveLength(1);
    await page.getByRole("button", { name: "Back" }).click();
    await page.getByRole("button", { name: "Back" }).click();
    await page.getByLabelText("Alert when glucose is below").fill("80");
    await next().click();
    await next().click();
    await expect.poll(() => answers).toHaveLength(2);

    answers[1](closesAbove(80));
    await expect.element(closing).toMatchTextContent("Glucose above 80 mg/dL.");
    answers[0](closesAbove(70));
    await new Promise((settled) => setTimeout(settled));

    await expect.element(closing).toMatchTextContent("Glucose above 80 mg/dL.");
  });

  it("says on the last step what closes the alert", async () => {
    await render(NewAlertPage, {});

    await toCheckStep();

    await expect
      .element(page.getByTestId("alert-auto-resolve"))
      .toMatchTextContent("The alert closes when this is true: Glucose above 70 mg/dL.");
  });

  it("creates the alert with the missing-data choice and freshness bound set under Advanced", async () => {
    await render(NewAlertPage, {});

    await setAdvanced();
    await next().click();
    await next().click();
    await page.getByRole("button", { name: "Create alert" }).click();

    await expect.poll(() => calls.created).toHaveLength(1);
    expect(calls.created[0]).toMatchObject({ onUnknown: "met", glucoseFreshnessMinutes: 20 });
    expect(calls.created[0]).not.toHaveProperty("clearGlucoseFreshness");
  });

  it("creates the alert without either field when Advanced is not touched", async () => {
    await render(NewAlertPage, {});

    await toCheckStep();
    await page.getByRole("button", { name: "Create alert" }).click();

    await expect.poll(() => calls.created).toHaveLength(1);
    const body = calls.created[0] as { onUnknown?: string; glucoseFreshnessMinutes?: number };
    expect(body.onUnknown ?? null).toBeNull();
    expect(body.glucoseFreshnessMinutes ?? null).toBeNull();
  });

  it("checks the history with the choice and bound the person set, before the alert exists", async () => {
    await render(NewAlertPage, {});

    await setAdvanced();
    await next().click();
    await next().click();

    await expect.poll(() => calls.searched.length).toBeGreaterThan(0);
    expect((calls.searched.at(-1) as { rule: unknown }).rule).toMatchObject({
      onUnknown: "met",
      glucoseFreshnessMinutes: 20,
    });
  });

  it("sends no bound to the history check once the bound is returned to the default", async () => {
    await render(NewAlertPage, {});

    await setAdvanced();
    await page.getByRole("button", { name: "Use the default" }).click();
    await next().click();
    await next().click();

    await expect.poll(() => calls.searched.length).toBeGreaterThan(0);
    const rule = (
      calls.searched.at(-1) as { rule: { onUnknown?: string; glucoseFreshnessMinutes?: number } }
    ).rule;
    expect(rule.onUnknown).toBe("met");
    expect(rule.glucoseFreshnessMinutes ?? null).toBeNull();
  });

  it("does not leave the settings step with a bound out of range", async () => {
    settingOptions = TIGHT_ALERT_SETTING_OPTIONS;
    await render(NewAlertPage, {});
    const min = TIGHT_ALERT_SETTING_OPTIONS.minGlucoseFreshnessMinutes!;
    const max = TIGHT_ALERT_SETTING_OPTIONS.maxGlucoseFreshnessMinutes!;

    await page.getByTestId("alert-type-low").click();
    await page.getByRole("button", { name: "Advanced" }).click();
    await page
      .getByLabelText("Minutes until a glucose reading counts as missing")
      .fill(String(max + 1));

    await expect
      .element(page.getByText(`Enter a whole number from ${min} to ${max}.`).first())
      .toBeVisible();
    await expect.element(next()).toBeDisabled();
  });

  it("shows what is set on the closed section", async () => {
    await render(NewAlertPage, {});

    await setAdvanced();
    await page
      .getByRole("button", { name: /Advanced/ })
      .first()
      .click();

    await expect
      .element(page.getByTestId("alert-advanced-summary"))
      .toMatchTextContent("Count the condition as true, 20 min");
  });

  it("keeps a name the person typed", async () => {
    await render(NewAlertPage, {});

    await toCheckStep();
    await page.getByLabelText("Name").fill("Night low");
    await page.getByRole("button", { name: "Create alert" }).click();

    await expect.poll(() => calls.created).toHaveLength(1);
    expect(calls.created[0]).toMatchObject({ name: "Night low" });
  });

  it("asks the user to try again when the alert cannot be created", async () => {
    calls.createError = new Error("network down");
    await render(NewAlertPage, {});

    await toCheckStep();
    await page.getByRole("button", { name: "Create alert" }).click();

    await expect.element(page.getByText("Could not create the alert. Try again.")).toBeVisible();
  });

  it("names the permission that the alert needs by its label", async () => {
    calls.createError = {
      status: 403,
      body: { message: "English", code: "rule_data_unreadable", scopes: ["devices.read"] },
    };
    await render(NewAlertPage, {});

    await toCheckStep();
    await page.getByRole("button", { name: "Create alert" }).click();

    await expect
      .element(page.getByText(/you need the permission “View device status”/))
      .toBeVisible();
  });

  it("goes back a step with what was set still in place", async () => {
    await render(NewAlertPage, {});

    await page.getByTestId("alert-type-low").click();
    await page.getByLabelText("Alert when glucose is below").fill("80");
    await next().click();
    await page.getByRole("button", { name: "Back" }).click();

    await expect.element(page.getByLabelText("Alert when glucose is below")).toHaveValue(80);
  });
});
