import { describe, it, expect } from "vitest";
import { AcknowledgedCard, ActiveAlertsCard, AlertCard } from "./alert.js";
import { cardButtons, cardFields, cardStyles, cardTexts, cardTitle } from "./card.test-utils.js";
import { decodeActionValue, encodeTenantKey } from "../lib/action-value.js";
import {
  AlertPayloadKind,
  Direction,
  MissingTherapySetting,
  SensorRangeSide,
  StateSpanCategory,
  TherapySource,
  type ChatActiveAlert,
} from "@nocturne/api-client";
import { parseAlertPayload } from "../alerts/parse-dispatch.js";
import { GlucoseCard } from "./glucose.js";
import { clockTime } from "../lib/reader-display.js";
import { CARD_TEXT } from "../lib/alert-card-text.js";
import { MISSING_SETTING_PHRASES } from "../lib/missing-setting-text.js";
import type { AlertPayload, AlertRecipient } from "../types.js";

const TENANT = "018f2a1b-3c4d-7000-8000-a1b2c3d4e5f6";
const EXCURSION = "33333333-3333-3333-3333-333333333333";

/**
 * Mirrors `encodeTelegramCallbackData` in `@chat-adapter/telegram` (`dist/index.js`), which the
 * package does not export: it prefixes `chat:` to `JSON.stringify({ a: actionId, v: value })` and
 * throws above 64 bytes, failing the whole delivery.
 */
const TELEGRAM_CALLBACK_DATA_LIMIT_BYTES = 64;
const telegramCallbackBytes = (actionId: string, value: string) =>
  Buffer.byteLength(`chat:${JSON.stringify({ a: actionId, v: value })}`, "utf8");

const payload: AlertPayload = {
  severity: "",
  tenantId: TENANT,
  excursionId: EXCURSION,
  ruleName: "Urgent low",
  subjectName: "Alex",
  glucoseValue: 54,
  trend: "SingleDown",
  trendRate: -1.4,
  readingTimestamp: "2026-01-01T00:00:00.000Z",
};

const inMmol: AlertRecipient = {
  canSetTherapy: false,
  canChangeRule: false,
  hasFullAccess: false,
  display: { unit: "mmol/L" },
};

const buttons = () => cardButtons(AlertCard({ payload }));

const ago = (minutes: number) =>
  new Intl.RelativeTimeFormat(new Intl.DateTimeFormat().resolvedOptions().locale, {
    style: "narrow",
    numeric: "auto",
  }).format(-minutes, "minute");

describe("names on a card", () => {
  const name = "<!here> @everyone";
  const shown = "<\u200B!here> @\u200Beveryone";

  it("names nobody in the chat by the names of a rule and a site", () => {
    const card = AlertCard({ payload: { ...payload, ruleName: name, subjectName: name } });

    expect(cardTitle(card)).toContain(shown);
    expect(cardTexts(card)[0]).toContain(shown);
    expect(
      cardTitle(AlertCard({ payload: { ...payload, kind: AlertPayloadKind.Held, ruleName: name } }))
    ).toContain(shown);
    expect(
      cardFields(
        ActiveAlertsCard({ excursions: [{ id: EXCURSION, ruleName: name }], clock: {} })
      )[0]
    ).toContain(shown);
  });
});

describe("AlertCard button values", () => {
  it("puts every button inside Telegram's callback_data budget", () => {
    expect(buttons()).not.toHaveLength(0);
    for (const { id, value } of buttons()) {
      expect(telegramCallbackBytes(id, value ?? "")).toBeLessThanOrEqual(
        TELEGRAM_CALLBACK_DATA_LIMIT_BYTES
      );
    }
  });

  it("addresses every button at the tenant and the excursion", () => {
    for (const { value } of buttons()) {
      expect(decodeActionValue(value)).toEqual({
        tenantKey: encodeTenantKey(TENANT),
        excursionId: EXCURSION,
        unreadableExcursion: false,
      });
    }
  });

  it("offers only the action the bot can carry out", () => {
    expect(buttons().map((b) => b.id)).toEqual(["ack_alert"]);
  });
});

describe("AlertCard for a rule that cannot run", () => {
  const owner: AlertRecipient = {
    canSetTherapy: true,
    canChangeRule: true,
    hasFullAccess: true,
    profileSource: TherapySource.Entered,
  };
  const writer: AlertRecipient = {
    canSetTherapy: true,
    canChangeRule: true,
    hasFullAccess: false,
    profileSource: TherapySource.Entered,
  };
  const caretaker: AlertRecipient = {
    canSetTherapy: false,
    canChangeRule: true,
    hasFullAccess: false,
  };
  const notice: AlertPayload = {
    ...payload,
    kind: "unevaluable",
    glucoseValue: undefined,
    trend: undefined,
    trendRate: undefined,
    severity: "critical",
  };

  it("names the rule, says it cannot run, and shows no reading or action", () => {
    const card = AlertCard({ payload: notice, recipient: caretaker });

    expect(cardTitle(card)).toBe("CRITICAL: Urgent low");
    expect(cardTexts(card)).toEqual([
      "This rule cannot run as set, so it sends no alerts. Open the rule, check its settings, and save it.",
    ]);
    expect(cardFields(card)).toHaveLength(0);
    expect(cardButtons(card)).toHaveLength(0);
  });

  it("says a rule whose repeat settings cannot run sends each alert one time", () => {
    const card = AlertCard({
      payload: { ...notice, kind: "repeat_unevaluable" },
      recipient: caretaker,
    });

    expect(cardTexts(card)).toEqual([
      "This rule sends alerts, but its repeat settings cannot run as set, so it sends each alert one time only. Open the rule, check its settings, and save it.",
    ]);
    expect(cardButtons(card)).toHaveLength(0);
  });

  it("says the first alert of a rule with no level 0 channel that sends goes to the next level", () => {
    const card = AlertCard({
      payload: { ...notice, kind: "no_level_zero_channel" },
      recipient: caretaker,
    });

    expect(cardTitle(card)).toBe("CRITICAL: Urgent low");
    expect(cardTexts(card)).toEqual([
      "No level 0 channel of this rule sends, so the first alert goes to the next level that has a channel that sends. Open the rule and check its channels.",
    ]);
    expect(cardFields(card)).toHaveLength(0);
    expect(cardButtons(card)).toHaveLength(0);
  });

  it.each([
    [
      "who cannot change the rule",
      { canSetTherapy: true, canChangeRule: false, hasFullAccess: false },
    ],
    ["who is not known", undefined],
  ])("tells a recipient %s only what is wrong with the rule", (_who, recipient) => {
    const text = (kind: AlertPayload["kind"]) =>
      cardTexts(AlertCard({ payload: { ...notice, kind }, recipient }));

    expect(text("unevaluable")).toEqual(["This rule cannot run as set, so it sends no alerts."]);
    expect(text("partly_unevaluable")).toEqual([
      "This rule sends alerts, but its auto-resolve or smart snooze conditions cannot run as set.",
    ]);
    expect(text("repeat_unevaluable")).toEqual([
      "This rule sends alerts, but its repeat settings cannot run as set, so it sends each alert one time only.",
    ]);
    expect(text("no_level_zero_channel")).toEqual([
      "No level 0 channel of this rule sends, so the first alert goes to the next level that has a channel that sends.",
    ]);
    const open = (category: StateSpanCategory, ruleCannotAlert: boolean) =>
      cardTexts(
        AlertCard({
          payload: { ...notice, kind: "open_state", openState: { category, ruleCannotAlert } },
        })
      );
    expect(open(StateSpanCategory.Exercise, false)).toEqual([CARD_TEXT.openExercise]);
    expect(open(StateSpanCategory.Exercise, true)).toEqual([CARD_TEXT.openExerciseSilent]);
    expect(open(StateSpanCategory.PumpConnectivity, false)).toEqual([CARD_TEXT.openPumpConnection]);
    expect(open(StateSpanCategory.PumpConnectivity, true)).toEqual([
      CARD_TEXT.openPumpConnectionSilent,
    ]);
    expect(text("forecast_off")).toEqual([CARD_TEXT.forecastOff]);
  });

  it.each([
    [
      MissingTherapySetting.Sensitivity,
      "no insulin sensitivity",
      "Set the insulin sensitivity in the therapy profile.",
    ],
    [MissingTherapySetting.CarbRatio, "no carb ratio", "Set a carb ratio in the therapy profile."],
    [
      MissingTherapySetting.InsulinActionTime,
      "no insulin action time",
      "Set a rapid-acting insulin and its action time in Devices.",
    ],
  ])(
    "tells an owner what to set when a rule's forecast lacks a setting: %s",
    (missingSetting, phrase, help) => {
      const card = AlertCard({
        payload: { ...notice, kind: "forecast_off", missingSetting },
        recipient: owner,
      });

      expect(cardTexts(card)).toEqual([
        `This rule uses the glucose forecast. Forecast off: ${phrase} set. ${help}`,
      ]);
    }
  );

  it("sends a therapy writer without full access to the patient record for the insulin", () => {
    const text = (missingSetting: MissingTherapySetting) =>
      cardTexts(
        AlertCard({
          payload: { ...notice, kind: "forecast_off", missingSetting },
          recipient: writer,
        })
      );

    expect(text(MissingTherapySetting.InsulinActionTime)).toEqual([
      "This rule uses the glucose forecast. Forecast off: no insulin action time set. Set a rapid-acting insulin and its action time in the patient record.",
    ]);
    expect(text(MissingTherapySetting.Sensitivity)).toEqual([
      "This rule uses the glucose forecast. Forecast off: no insulin sensitivity set. Set the insulin sensitivity in the therapy profile.",
    ]);
  });

  it.each([
    [
      "an app that is known",
      { profileSource: TherapySource.Synced, profileApp: "Loop" },
      "Loop manages this profile and did not send a carb ratio. Set the value in Loop, or copy the profile to set it in Nocturne.",
    ],
    [
      "an app that is not known",
      { profileSource: TherapySource.Synced },
      "Another app manages this profile and did not send a carb ratio. Set the value in that app, or copy the profile to set it in Nocturne.",
    ],
    [
      "an import",
      { profileSource: TherapySource.Imported },
      "This profile was imported without a carb ratio. Copy the profile to set the value in Nocturne.",
    ],
    ["a source this build does not know", { profileSource: "Future" }, "View the therapy profile."],
    ["a server that does not say", { profileSource: undefined }, "View the therapy profile."],
  ])(
    "never sends a person to set a value of a profile from %s on the profile page",
    (_from, profile, help) => {
      const text = (recipient: AlertRecipient, missingSetting: MissingTherapySetting) =>
        cardTexts(
          AlertCard({ payload: { ...notice, kind: "forecast_off", missingSetting }, recipient })
        );

      expect(text({ ...owner, ...profile }, MissingTherapySetting.CarbRatio)).toEqual([
        `This rule uses the glucose forecast. Forecast off: no carb ratio set. ${help}`,
      ]);
      // Held outside the profile, so it is set in Nocturne whoever manages the profile.
      expect(text({ ...owner, ...profile }, MissingTherapySetting.AbsorptionRate)).toEqual([
        "This rule uses the glucose forecast. Forecast off: no carbs absorbed per hour set. Set the carbs absorbed per hour in the patient record.",
      ]);
    }
  );

  it.each([
    ["who cannot set therapy", caretaker],
    ["who is not known", undefined],
  ])("tells a recipient %s only what is missing", (_who, recipient) => {
    const text = (missingSetting?: MissingTherapySetting) =>
      cardTexts(
        AlertCard({ payload: { ...notice, kind: "forecast_off", missingSetting }, recipient })
      );

    for (const setting of Object.values(MissingTherapySetting)) {
      expect(text(setting), setting).toEqual([
        `This rule uses the glucose forecast. Forecast off: ${MISSING_SETTING_PHRASES[setting]} set.`,
      ]);
    }
    const generic =
      "This rule uses the glucose forecast, but there is no forecast because a therapy setting is not set.";
    expect(text()).toEqual([generic]);
    expect(text("future_setting" as MissingTherapySetting)).toEqual([generic]);
  });

  it("says a rule that uses the forecast has none because a setting is not set", () => {
    const card = AlertCard({ payload: { ...notice, kind: "forecast_off" }, recipient: owner });

    expect(cardTitle(card)).toBe("CRITICAL: Urgent low");
    expect(cardTexts(card)).toEqual([
      "This rule uses the glucose forecast, but there is no forecast because a therapy setting is not set. Open the rule to see which setting.",
    ]);
    expect(cardFields(card)).toHaveLength(0);
    expect(cardButtons(card)).toHaveLength(0);
  });

  it("keeps the generic forecast text for a setting this build does not know", () => {
    const card = AlertCard({
      payload: {
        ...notice,
        kind: "forecast_off",
        missingSetting: "future_setting" as MissingTherapySetting,
      },
      recipient: owner,
    });

    expect(cardTexts(card)).toEqual([
      `${CARD_TEXT.forecastOff} Open the rule to see which setting.`,
    ]);
  });

  it("says a rule whose auto-resolve or smart snooze cannot run still sends alerts", () => {
    const card = AlertCard({
      payload: { ...notice, kind: "partly_unevaluable" },
      recipient: caretaker,
    });

    expect(cardTitle(card)).toBe("CRITICAL: Urgent low");
    expect(cardTexts(card)).toEqual([
      "This rule sends alerts, but its auto-resolve or smart snooze conditions cannot run as set. Open the rule, check its settings, and save it.",
    ]);
    expect(cardFields(card)).toHaveLength(0);
    expect(cardButtons(card)).toHaveLength(0);
  });

  it("renders the notice for a rule whose condition type the engine does not know", () => {
    const card = AlertCard({ payload: { ...notice, alertType: undefined } });

    expect(cardTitle(card)).toBe("CRITICAL: Urgent low");
    expect(cardButtons(card)).toHaveLength(0);
  });
});

describe("AlertCard for a rule held for 24 hours", () => {
  const held: AlertPayload = {
    ...payload,
    kind: "held",
    glucoseValue: undefined,
    trend: undefined,
    trendRate: undefined,
    severity: "warning",
    heldFacts: [
      { fact: "glucose", reason: "stale" },
      { fact: "pump", reason: "absent" },
    ],
  };

  it("names the rule, says it waits for data, lists each fact, and offers no action", () => {
    const card = AlertCard({ payload: held });

    expect(cardTitle(card)).toBe("Warning: Urgent low");
    expect(cardTexts(card)).toEqual([
      "This rule has waited 24 hours for usable data, so it cannot send alerts until usable data comes back.",
    ]);
    expect(cardFields(card)).toEqual(["Glucose readings: Too old", "Pump data: Missing"]);
    expect(cardButtons(card)).toHaveLength(0);
  });

  it("says the alert is closed when the hold closed one", () => {
    const card = AlertCard({ payload: { ...held, kind: "held_closed" } });

    expect(cardTexts(card)).toEqual([
      "This alert had no usable data for 24 hours, so Nocturne closes the alert. The rule cannot send alerts until usable data comes back.",
    ]);
    expect(cardButtons(card)).toHaveLength(0);
  });

  it("shows a fact or reason this build does not know as it was sent", () => {
    const card = AlertCard({
      payload: { ...held, heldFacts: [{ fact: "warp_core", reason: "melted" }] },
    });

    expect(cardFields(card)).toEqual(["warp_core: melted"]);
  });
});

describe("AlertCard with no glucose reading", () => {
  const signalLoss: AlertPayload = {
    ...payload,
    alertType: "signal_loss",
    ruleName: "Signal loss",
    glucoseValue: undefined,
    trend: undefined,
    trendRate: undefined,
  };

  it("says the same for a staleness alert", () => {
    const card = AlertCard({ payload: { ...signalLoss, alertType: "staleness" } });

    expect(cardTexts(card)).toContain("There is no glucose reading for Alex.");
  });

  it("does not say there is no reading for another kind that has no value", () => {
    const card = AlertCard({
      payload: { ...signalLoss, alertType: "threshold", subjectName: "Test fire" },
    });

    expect(cardTexts(card).join(" ")).not.toContain("no glucose reading");
    expect(cardTexts(card)).toContain("Test fire is N/A");
    expect(cardFields(card).some((f) => f.startsWith("Time: "))).toBe(true);
  });

  it("says there is no reading and shows no reading time, and can still be acknowledged", () => {
    const card = AlertCard({ payload: signalLoss });

    expect(cardTexts(card)).toContain("There is no glucose reading for Alex.");
    expect(cardTexts(card).join(" ")).not.toMatch(/N\/A|Alex is/);
    expect(cardFields(card)).toHaveLength(0);
    expect(cardButtons(card).map((b) => b.id)).toEqual(["ack_alert"]);
  });
});

describe("AlertCard in the reader's units", () => {
  it.each([
    ["mmol/L", inMmol, "Alex is 3.0 mmol/L v", "Rate: -0.08 mmol/L/min"],
    ["mg/dL when they are not known", undefined, "Alex is 54 mg/dL v", "Rate: -1.4 mg/dL/min"],
  ])("writes the reading and its rate in %s", (_units, recipient, text, rate) => {
    const card = AlertCard({ payload, recipient });

    expect(cardTexts(card)).toContain(text);
    expect(cardFields(card)).toContain(rate);
  });

  it.each([0.05, 0, -0.05])("gives a rate of %d, which rounds to zero, no sign", (trendRate) => {
    const card = AlertCard({ payload: { ...payload, trendRate }, recipient: inMmol });

    expect(cardFields(card)).toContain("Rate: 0.00 mmol/L/min");
  });

  it("marks a rise with a plus", () => {
    const card = AlertCard({ payload: { ...payload, trendRate: 2 }, recipient: inMmol });

    expect(cardFields(card)).toContain("Rate: +0.11 mmol/L/min");
  });

  it("leaves out a reading time that is not a date", () => {
    const card = AlertCard({ payload: { ...payload, readingTimestamp: "" } });

    expect(cardFields(card)).toEqual(["Rate: -1.4 mg/dL/min"]);
  });
});

describe("AlertCard for an alert a forecast or loop condition started", () => {
  it("names the curve, the time ahead and the value that met the condition", () => {
    const card = AlertCard({
      payload: {
        ...payload,
        alertType: "predicted",
        metBy: [
          { leafId: 0, kind: "predicted", curve: "cob", offsetMinutes: 20, value: 65 },
          { leafId: 1, kind: "carbs_required", value: 12 },
          { leafId: 2, kind: "eventual_glucose", value: 75 },
        ],
      },
    });

    expect(cardFields(card)).toEqual(
      expect.arrayContaining([
        "COB forecast: 65 mg/dL in 20 minutes",
        "Carbs needed: 12 g",
        "Eventual glucose: 75 mg/dL",
      ])
    );
  });

  it("says now for a forecast point of the current minute", () => {
    const card = AlertCard({
      payload: {
        ...payload,
        metBy: [{ leafId: 0, kind: "predicted", curve: "cob", offsetMinutes: 0, value: 65 }],
      },
    });

    expect(cardFields(card)).toContain("COB forecast: 65 mg/dL now");
  });

  it("shows the forecast in the reader's unit, and a curve this build does not know as it was sent", () => {
    const card = AlertCard({
      payload: {
        ...payload,
        metBy: [{ leafId: 0, kind: "predicted", curve: "ar2", offsetMinutes: 5, value: 72 }],
      },
      recipient: inMmol,
    });

    expect(cardFields(card)).toContain("ar2: 4.0 mmol/L in 5 minutes");
  });

  it("keys each line on its condition, so two from one curve both show", () => {
    const card = AlertCard({
      payload: {
        ...payload,
        metBy: [
          { leafId: 0, kind: "predicted", curve: "cob", offsetMinutes: 20, value: 65 },
          { leafId: 2, kind: "predicted", curve: "cob", offsetMinutes: 30, value: 190 },
        ],
      },
    });

    expect(cardFields(card).filter((f) => f.startsWith("COB forecast"))).toEqual([
      "COB forecast: 65 mg/dL in 20 minutes",
      "COB forecast: 190 mg/dL in 30 minutes",
    ]);
  });

  it("gives the limit first and its source second, and a fact this build does not know as it was sent", () => {
    const card = AlertCard({
      payload: {
        ...payload,
        metBy: [
          {
            leafId: 0,
            kind: "threshold",
            value: 66,
            limit: 70,
            limitFact: "target_low",
            limitOffset: -10,
          },
          { leafId: 1, kind: "threshold", value: 76, limit: 80, limitFact: "target_low" },
          {
            leafId: 2,
            kind: "predicted",
            curve: "default",
            offsetMinutes: 15,
            value: 49,
            limit: 50,
            limitFact: "latest_glucose",
            limitOffset: -30,
          },
          {
            leafId: 3,
            kind: "eventual_glucose",
            value: 200,
            limit: 180,
            limitFact: "target_middle",
          },
          {
            leafId: 4,
            kind: "eventual_glucose",
            value: 220,
            limit: 200,
            limitFact: "target_high",
            limitOffset: 20,
          },
        ],
      },
    });

    expect(cardFields(card)).toEqual(
      expect.arrayContaining([
        "Glucose: 66 mg/dL, limit 70 mg/dL (target low minus 10 mg/dL)",
        "Glucose: 76 mg/dL, limit 80 mg/dL (target low)",
        "Default forecast: 49 mg/dL in 15 minutes, limit 50 mg/dL (latest glucose minus 30 mg/dL)",
        "Eventual glucose: 200 mg/dL, limit 180 mg/dL (target_middle)",
        "Eventual glucose: 220 mg/dL, limit 200 mg/dL (target high plus 20 mg/dL)",
      ])
    );
  });

  it("shows nothing for a kind this build does not know, or with no met point", () => {
    const fields = cardFields(AlertCard({ payload }));
    const unknown = cardFields(
      AlertCard({ payload: { ...payload, metBy: [{ leafId: 0, kind: "warp_core", value: 1 }] } })
    );

    expect(unknown).toEqual(fields);
  });
});

describe("AcknowledgedCard", () => {
  it("states the outcome and offers no action", () => {
    const card = AcknowledgedCard({ detail: "By Sam Tester." });

    expect(cardButtons(card)).toHaveLength(0);
    expect(cardTitle(card)).toBe("Alert acknowledged");
    expect(cardTexts(card)).toContain("By Sam Tester.");
  });
});

describe("ActiveAlertsCard", () => {
  const excursion = (
    id: string,
    ruleName: string,
    over: Partial<ChatActiveAlert> = {}
  ): ChatActiveAlert => ({
    id,
    ruleName,
    startedAt: new Date(Date.now() - 12 * 60_000).toISOString(),
    ...over,
  });

  it("renders one row per active excursion, acknowledged ones marked", () => {
    const card = ActiveAlertsCard({
      clock: {},
      excursions: [
        excursion("e1", "Urgent low"),
        excursion("e2", "High", { acknowledgedAt: new Date().toISOString() }),
      ],
    });

    expect(cardTitle(card)).toBe("Active alerts");
    expect(cardFields(card)).toEqual([
      `Urgent low: Firing, started ${ago(12)}`,
      `High: Acknowledged, started ${ago(12)}`,
    ]);
  });

  it("marks a snoozed excursion with the time the server resumes it", () => {
    const until = new Date(Date.now() + 20 * 60_000).toISOString();
    const card = ActiveAlertsCard({
      excursions: [excursion("e1", "Low", { snoozedUntil: until })],
      clock: { timeZone: "Australia/Adelaide", hourCycle: "h23" },
    });

    expect(cardFields(card)).toEqual([
      `Low: Snoozed until ${clockTime(until, { timeZone: "Australia/Adelaide", hourCycle: "h23" })}, started ${ago(12)}`,
    ]);
  });

  it("reads an acknowledged excursion as acknowledged even while snoozed", () => {
    const card = ActiveAlertsCard({
      clock: {},
      excursions: [
        excursion("e1", "Low", {
          acknowledgedAt: new Date().toISOString(),
          snoozedUntil: new Date(Date.now() + 60_000).toISOString(),
        }),
      ],
    });

    expect(cardFields(card)).toEqual([`Low: Acknowledged, started ${ago(12)}`]);
  });

  it("says so rather than printing a bogus age when the start time is missing", () => {
    const card = ActiveAlertsCard({
      clock: {},
      excursions: [excursion("e1", "Urgent low", { startedAt: undefined })],
    });

    expect(cardFields(card)).toEqual(["Urgent low: Firing, started at an unknown time"]);
  });
});

describe("AlertCard severity", () => {
  const card = (severity: unknown) =>
    AlertCard({ payload: { ...payload, severity } as unknown as AlertPayload });

  const rendering = (severity: unknown) =>
    JSON.stringify({
      title: cardTitle(card(severity)),
      texts: cardTexts(card(severity)),
      fields: cardFields(card(severity)),
      styles: cardStyles(card(severity)),
    });

  it("tells a critical alert apart from a warning", () => {
    expect(rendering("critical")).not.toBe(rendering("warning"));
  });

  it("marks every severity the API sends, each one distinctly", () => {
    expect(cardTitle(card("critical"))).toBe("CRITICAL: Urgent low");
    expect(cardTitle(card("warning"))).toBe("Warning: Urgent low");
    expect(cardTitle(card("info"))).toBe("Info: Urgent low");
  });

  it("emphasises the reading only when the alert is critical", () => {
    expect(cardStyles(card("critical"))).toContain("bold");
    for (const severity of ["warning", "info", undefined, "meltdown"]) {
      expect(cardStyles(card(severity))).not.toContain("bold");
    }
  });

  it("falls back to a plain alert when the severity is missing or unrecognised", () => {
    for (const severity of [undefined, null, "", "meltdown", 7, {}]) {
      expect(cardTitle(card(severity))).toBe("Alert: Urgent low");
      expect(cardButtons(card(severity))).toHaveLength(1);
    }
  });
});

describe("a reading past the sensor's range", () => {
  const past = parseAlertPayload({
    ...payload,
    glucoseValue: 401,
    trend: "Flat",
    trendRate: null,
    outsideSensorRange: "Above",
    metBy: [
      {
        leafId: 0,
        kind: "threshold",
        value: 401,
        limit: 180,
        limitFact: "target_high",
        outsideSensorRange: "Above",
      },
      {
        leafId: 1,
        kind: "predicted",
        curve: "iob",
        offsetMinutes: 20,
        value: 390,
        outsideSensorRange: "Above",
      },
    ],
  })!;

  it("is HIGH on the alert card, with no number, unit or flat arrow", () => {
    const card = AlertCard({ payload: past });

    expect(cardTexts(card)).toContain("Alex is HIGH");
    expect(cardFields(card).join(" ")).toContain("Glucose: HIGH, limit 180 mg/dL");
    expect(cardFields(card)).toContain("IOB forecast (estimate): 390 mg/dL in 20 minutes");
    expect([...cardTexts(card), ...cardFields(card)].join(" ")).not.toContain("401");
  });

  it.each([
    [undefined, "limit HIGH (latest glucose)"],
    [-30, "limit (estimate) 371 mg/dL (latest glucose minus 30 mg/dL)"],
  ])("marks a limit taken from it, offset %s", (limitOffset, text) => {
    const limit = 401 + (limitOffset ?? 0);
    const metBy = [
      {
        kind: "predicted",
        curve: "iob",
        value: 360,
        limit,
        limitFact: "latest_glucose",
        limitOffset,
        outsideSensorRange: "Above",
      },
    ];

    expect(cardFields(AlertCard({ payload: { ...past, metBy } })).join(" ")).toContain(text);
  });

  it("is HIGH on the glucose card", () => {
    const card = GlucoseCard({
      unit: "mg/dL",
      reading: {
        sgv: 401,
        mills: Date.now(),
        direction: Direction.Flat,
        outsideSensorRange: SensorRangeSide.Above,
      },
    });

    expect(cardFields(card)).toContain("BG: HIGH");
  });
});
