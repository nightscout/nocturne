import { describe, expect, it } from "vitest";
import {
  AlertConditionType,
  AlertLimitFact,
  AlertRuleSeverity,
  ForecastCurve,
  MissingTherapySetting,
  TherapySource,
  NotificationLabel,
} from "@nocturne/api-client";
import {
  CARD_TEXT,
  CURVE_NAMES,
  FACT_NAMES,
  LIMIT_FACT_NAMES,
  MISSING_SETTING_HELP,
  MISSING_SETTING_PHRASES,
  REASONS,
  SEVERITY_TITLES,
  describeMetBy,
  forecastOffText,
  ruleNoticeText,
} from "@nocturne/bot/alert-text";
import { missingTherapySettingCopy } from "#lib/utils/missing-therapy-setting.svelte.js";
import { resolveNotificationLabel } from "#lib/utils/notification-labels.svelte.js";
import { forecastCurveLabel, limitFactWords } from "./alert-labels.svelte";
import { KNOWN_FACTS, KNOWN_REASONS, heldFactName, heldReason } from "./holdText.svelte";
import { metPointText } from "./metByText.svelte";
import { severityLabel } from "./severityLabel.svelte";

/** The only ways the bot's words may differ from the app's. */
const ALLOWED_DIFFERENCES = {
  /** A bot field value starts with a capital; the app's reason continues a sentence. */
  reasonFirstLetter: (appReason: string) => appReason.charAt(0).toUpperCase() + appReason.slice(1),
  /** The bot shouts these severities in a card title. */
  shoutedSeverities: new Set<AlertRuleSeverity>([AlertRuleSeverity.Critical]),
  /** The app's held subtitle sends a reader who can change the rule to its page. */
  heldSubtitleSuffix: " Open the rule to see the cause.",
};

const sorted = (keys: Iterable<string>) => [...keys].sort();

const HERE = { enteredHere: true, profileName: null } as const;

describe("the app's and the bot's alert text", () => {
  it("names the same held facts", () => {
    expect(sorted(Object.keys(FACT_NAMES))).toEqual(sorted(KNOWN_FACTS));
    for (const fact of KNOWN_FACTS) {
      expect(FACT_NAMES[fact], fact).toBe(heldFactName(fact));
    }
  });

  it("names the same held reasons", () => {
    expect(sorted(Object.keys(REASONS))).toEqual(sorted(KNOWN_REASONS));
    for (const reason of KNOWN_REASONS) {
      expect(REASONS[reason], reason).toBe(
        ALLOWED_DIFFERENCES.reasonFirstLetter(heldReason(reason))
      );
    }
  });

  it("titles the same severities", () => {
    const severities = Object.values<AlertRuleSeverity>(AlertRuleSeverity);
    expect(sorted(Object.keys(SEVERITY_TITLES))).toEqual(sorted(severities));
    for (const severity of severities) {
      const label = severityLabel(severity);
      const expected = ALLOWED_DIFFERENCES.shoutedSeverities.has(severity)
        ? label.toUpperCase()
        : label;
      expect(SEVERITY_TITLES[severity], severity).toBe(expected);
    }
  });

  it("names the same forecast curves", () => {
    const curves = Object.values<ForecastCurve>(ForecastCurve);
    expect(sorted(Object.keys(CURVE_NAMES))).toEqual(sorted(curves));
    for (const curve of curves) {
      expect(CURVE_NAMES[curve], curve).toBe(forecastCurveLabel(curve));
    }
  });

  it("names the same limit facts", () => {
    const facts = Object.values<AlertLimitFact>(AlertLimitFact);
    expect(sorted(Object.keys(LIMIT_FACT_NAMES))).toEqual(sorted(facts));
    for (const fact of facts) {
      expect(LIMIT_FACT_NAMES[fact], fact).toBe(limitFactWords(fact));
    }
  });

  it("says the same of what met an alert's conditions", () => {
    const points = [
      {
        leafId: 0,
        kind: AlertConditionType.Predicted,
        curve: ForecastCurve.Uam,
        offsetMinutes: 1,
        value: 64,
      },
      { leafId: 1, kind: AlertConditionType.Predicted, offsetMinutes: 20, value: 64 },
      {
        leafId: 2,
        kind: AlertConditionType.Threshold,
        value: 66,
        limit: 70,
        limitFact: AlertLimitFact.TargetLow,
        limitOffset: -10,
      },
      {
        leafId: 3,
        kind: AlertConditionType.EventualGlucose,
        value: 220,
        limit: 200,
        limitFact: AlertLimitFact.TargetHigh,
        limitOffset: 20,
      },
      { leafId: 4, kind: AlertConditionType.CarbsRequired, value: 12 },
      {
        leafId: 5,
        kind: AlertConditionType.Predicted,
        curve: ForecastCurve.Iob,
        offsetMinutes: 0,
        value: 66,
      },
    ];

    expect(points.map(metPointText)).toEqual(
      describeMetBy(points, "mg/dL").map(({ label, value }) => `${label}: ${value}`)
    );
  });

  it("names the same missing therapy settings, with the app's sentence and its help for an owner", () => {
    const settings = Object.values<MissingTherapySetting>(MissingTherapySetting);
    expect(sorted(Object.keys(MISSING_SETTING_PHRASES))).toEqual(sorted(settings));
    expect(sorted(Object.keys(MISSING_SETTING_HELP))).toEqual(sorted(settings));
    for (const setting of settings) {
      const copy = missingTherapySettingCopy(setting, ["*"], HERE);
      expect(`Forecast off: ${MISSING_SETTING_PHRASES[setting]} set.`, setting).toBe(
        copy.forecastOff
      );
      expect(MISSING_SETTING_HELP[setting], setting).toBe(copy.fix?.help);
    }
  });

  it.each([
    { reader: "an owner", granted: ["*"], hasFullAccess: true },
    { reader: "another therapy writer", granted: ["therapy.readwrite"], hasFullAccess: false },
  ])(
    "words the forecast-off card as the app's notice to $reader for each missing setting",
    ({ granted, hasFullAccess }) => {
      for (const setting of Object.values<MissingTherapySetting>(MissingTherapySetting)) {
        const copy = missingTherapySettingCopy(setting, granted, HERE);
        expect(copy.fix, setting).not.toBeNull();
        expect(
          forecastOffText(setting, {
            canSetTherapy: true,
            canChangeRule: false,
            hasFullAccess,
            profileSource: TherapySource.Entered,
          }),
          setting
        ).toBe(`This rule uses the glucose forecast. ${copy.forecastOff} ${copy.fix?.help}`);
      }
    }
  );

  it.each([
    {
      source: TherapySource.Synced,
      app: "Glooko",
      manager: { app: "Glooko", imported: false, profileName: null },
    },
    {
      source: TherapySource.Synced,
      app: undefined,
      manager: { app: null, imported: false, profileName: null },
    },
    {
      source: TherapySource.Imported,
      app: undefined,
      manager: { app: null, imported: true, profileName: null },
    },
    { source: undefined, app: undefined, manager: undefined },
    { source: TherapySource.None, app: undefined, manager: "nobody" as const },
  ])(
    "sends an owner to the same place as the app for a profile whose source is $source ($app)",
    ({ source, app, manager }) => {
      for (const setting of Object.values<MissingTherapySetting>(MissingTherapySetting)) {
        const copy = missingTherapySettingCopy(setting, ["*"], manager);
        const help = [copy.managed, copy.view?.text, copy.fix?.help].filter(Boolean).join(" ");
        expect(
          forecastOffText(setting, {
            canSetTherapy: true,
            canChangeRule: false,
            hasFullAccess: true,
            profileSource: source,
            profileApp: app,
          }),
          setting
        ).toBe(`This rule uses the glucose forecast. ${copy.forecastOff} ${help}`);
      }
    }
  );

  it.each([
    {
      reader: "who can change the rule and set therapy",
      granted: ["alerts.readwrite", "therapy.readwrite"],
      recipient: { canSetTherapy: true, canChangeRule: true, hasFullAccess: false },
    },
    {
      reader: "who can change the rule only",
      granted: ["alerts.readwrite"],
      recipient: { canSetTherapy: false, canChangeRule: true, hasFullAccess: false },
    },
    {
      reader: "who can set therapy only",
      granted: ["alerts.read", "therapy.readwrite"],
      recipient: { canSetTherapy: true, canChangeRule: false, hasFullAccess: false },
    },
    {
      reader: "whose permissions are not known",
      granted: undefined,
      recipient: { canSetTherapy: false, canChangeRule: false, hasFullAccess: false },
    },
  ])("gives a reader $reader the same text for each rule notice", ({ granted, recipient }) => {
    const app = (label: NotificationLabel) => resolveNotificationLabel(label, granted);

    expect(ruleNoticeText("unevaluable", recipient)).toBe(
      app(NotificationLabel.AlertUnevaluableSubtitle)
    );
    expect(ruleNoticeText("partlyUnevaluable", recipient)).toBe(
      app(NotificationLabel.AlertPartlyUnevaluableSubtitle)
    );
    expect(ruleNoticeText("repeatUnevaluable", recipient)).toBe(
      app(NotificationLabel.AlertRepeatUnevaluableSubtitle)
    );
    expect(ruleNoticeText("noLevelZeroChannel", recipient)).toBe(
      app(NotificationLabel.AlertNoLevelZeroChannelSubtitle)
    );
    expect(ruleNoticeText("openExercise", recipient)).toBe(
      app(NotificationLabel.AlertOpenExerciseSubtitle)
    );
    expect(ruleNoticeText("openExerciseSilent", recipient)).toBe(
      app(NotificationLabel.AlertOpenExerciseSilentSubtitle)
    );
    expect(ruleNoticeText("openPumpConnection", recipient)).toBe(
      app(NotificationLabel.AlertOpenPumpConnectionSubtitle)
    );
    expect(ruleNoticeText("openPumpConnectionSilent", recipient)).toBe(
      app(NotificationLabel.AlertOpenPumpConnectionSilentSubtitle)
    );
    expect(forecastOffText(undefined, recipient)).toBe(
      app(NotificationLabel.AlertForecastOffSubtitle)
    );
    expect(
      CARD_TEXT.held + (recipient.canChangeRule ? ALLOWED_DIFFERENCES.heldSubtitleSuffix : "")
    ).toBe(app(NotificationLabel.AlertHeldSubtitle));
    expect(CARD_TEXT.heldClosed).toBe(app(NotificationLabel.AlertHeldClosedSubtitle));
  });
});
