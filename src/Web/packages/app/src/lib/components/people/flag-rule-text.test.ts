import { afterEach, describe, expect, it } from "vitest";
import { FlagRuleComparison, FlagRuleSource, NotificationUrgency } from "@nocturne/api-client";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { makeRule, makeRuleReason } from "./flag-rule-fixtures.js";
import {
  cannotCheckSentence,
  factShortLabel,
  previewIncompleteSentence,
  previewNoPeopleSentence,
  previewPendingSentence,
  previewSentence,
  ruleChipText,
  ruleLevelLabel,
  ruleLevelWord,
  ruleReasonDetails,
  ruleReasonLines,
  ruleReasonPhrase,
  ruleReasonShort,
  ruleSentence,
} from "./flag-rule-text.svelte.js";

const meanReason = makeRuleReason({
  field: "mean",
  label: "Mean glucose",
  unit: "mg/dL",
  range: undefined,
  value: 180,
  ruleValue: 160,
});

afterEach(() => {
  glucoseUnits.current = "mg/dl";
});

describe("rule reason phrases", () => {
  it("states a percent figure, its period and the viewer's own rule", () => {
    expect(ruleReasonPhrase(makeRuleReason())).toBe(
      "Time below consensus range: 6.5% in the last 14 days. Your rule: above 4%"
    );
  });

  it("does not say whose a team's rule is, with a period and without one", () => {
    const team = { id: "0193b6a0-0000-7000-8000-0000000000b1", name: "Ward 4" };

    expect(ruleReasonPhrase(makeRuleReason({ source: FlagRuleSource.Team, team }))).toBe(
      "Time below consensus range: 6.5% in the last 14 days. Rule: above 4%"
    );
    expect(
      ruleReasonPhrase(
        makeRuleReason({
          source: FlagRuleSource.Team,
          team,
          dataset: "current_status",
          field: "hoursSinceReading",
          label: "Hours since the last reading",
          unit: "h",
          range: undefined,
          value: 3,
          comparison: FlagRuleComparison.Below,
          ruleValue: 5,
          days: undefined,
        })
      )
    ).toBe("Hours since the last reading: 3 h. Rule: below 5 h");
    expect(
      ruleReasonPhrase(makeRuleReason({ source: FlagRuleSource.Team, team, comparison: FlagRuleComparison.Below }))
    ).toBe("Time below consensus range: 6.5% in the last 14 days. Rule: below 4%");
    expect(
      ruleReasonPhrase(makeRuleReason({ source: FlagRuleSource.Team, team, days: undefined }))
    ).toBe("Time below consensus range: 6.5%. Rule: above 4%");
  });

  it("states a glucose figure and the rule's value in mg/dL", () => {
    glucoseUnits.current = "mg/dl";

    expect(ruleReasonPhrase(meanReason)).toBe("Mean glucose: 180 mg/dL in the last 14 days. Your rule: above 160 mg/dL");
  });

  it("states a glucose figure and the rule's value in mmol/L", () => {
    glucoseUnits.current = "mmol";

    expect(ruleReasonPhrase(meanReason)).toBe("Mean glucose: 10 mmol/L in the last 14 days. Your rule: above 8.9 mmol/L");
  });

  it("states a live figure with no period, below and above", () => {
    const live = makeRuleReason({
      field: "sensorHoursLeft",
      label: "Sensor hours left",
      unit: "h",
      range: undefined,
      value: 12,
      comparison: FlagRuleComparison.Below,
      ruleValue: 24,
      days: undefined,
      from: undefined,
      to: undefined,
    });

    expect(ruleReasonPhrase(live)).toBe("Sensor hours left: 12 h. Your rule: below 24 h");
    expect(ruleReasonPhrase({ ...live, comparison: FlagRuleComparison.Above })).toBe(
      "Sensor hours left: 12 h. Your rule: above 24 h"
    );
  });

  it("states a period of one day in the singular, below the rule", () => {
    expect(ruleReasonPhrase(makeRuleReason({ days: 1, comparison: FlagRuleComparison.Below }))).toBe(
      "Time below consensus range: 6.5% in the last 1 day. Your rule: below 4%"
    );
  });
});

describe("short rule reasons", () => {
  it.each([
    ["timeInRangePercent", "Time in consensus range", 43, "TIR 43% (14 days)"],
    ["timeBelow", "Time below consensus range", 6.2, "Below 70 6.2% (14 days)"],
    ["timeVeryLow", "Time very low", 1.5, "Below 54 1.5% (14 days)"],
    ["timeAbove", "Time above consensus range", 30, "Above 180 30% (14 days)"],
    ["timeVeryHigh", "Time very high", 12, "Above 250 12% (14 days)"],
    ["timeInOwnRange", "Time in own range", 50, "In own range 50% (14 days)"],
    ["timeBelowOwnRange", "Time below own range", 5, "Below own range 5% (14 days)"],
    ["timeAboveOwnRange", "Time above own range", 40, "Above own range 40% (14 days)"],
    ["sensorWornPercent", "Sensor worn", 61, "Wear 61% (14 days)"],
  ])("names %s by its short name, with the period", (field, label, value, short) => {
    expect(ruleReasonShort(makeRuleReason({ field, label, value }))).toBe(short);
  });

  it("names a fact with no short name by its own label", () => {
    expect(ruleReasonShort(makeRuleReason({ field: "cv", label: "CV", value: 38 }))).toBe("CV 38% (14 days)");
  });

  it("states one fact over two periods as two figures, each with its period", () => {
    expect(ruleReasonShort(makeRuleReason({ value: 2, days: 1 }))).toBe("Below 70 2% (1 day)");
    expect(ruleReasonShort(makeRuleReason({ value: 6.2, days: 14 }))).toBe("Below 70 6.2% (14 days)");
  });

  it.each([
    ["hoursSinceReading", "h", 3, "Since last reading 3 h"],
    ["sensorHoursLeft", "h", 12, "Sensor time left 12 h"],
    ["siteHoursLeft", "h", 6, "Site time left 6 h"],
    ["insulinOnBoard", "U", 2.5, "IOB 2.5 U"],
    ["carbsOnBoard", "g", 30, "COB 30 g"],
  ])("names the live fact %s by its short name", (field, unit, value, short) => {
    expect(ruleReasonShort(makeRuleReason({ dataset: "current_status", field, unit, value, days: undefined }))).toBe(
      short
    );
  });

  it("names a glucose edge and a glucose figure in the viewer's unit", () => {
    glucoseUnits.current = "mmol";

    expect(ruleReasonShort(makeRuleReason({ value: 6.2 }))).toBe("Below 3.9 6.2% (14 days)");
    expect(ruleReasonShort(meanReason)).toBe("Mean 10 mmol/L (14 days)");
  });

  it("keeps a fact of another dataset by its own label", () => {
    expect(factShortLabel("device_status", "reservoir", "Reservoir")).toBe("Reservoir");
    expect(factShortLabel("current_status", "timeBelow", "Odd")).toBe("Odd");
  });
});

describe("rule chips", () => {
  it("states a period rule's short name, comparison, value and period", () => {
    expect(ruleChipText(makeRule({ field: "timeInRangePercent", comparison: FlagRuleComparison.Below, value: 50 }), "Time in consensus range", "%")).toBe(
      "TIR < 50% · 14 days"
    );
    expect(ruleChipText(makeRule(), "Time below consensus range", "%")).toBe("Below 70 > 4% · 14 days");
  });

  it("states a live rule with no period", () => {
    const rule = makeRule({ dataset: "current_status", field: "hoursSinceReading", days: undefined, value: 2 });

    expect(ruleChipText(rule, "Hours since the last reading", "h")).toBe("Since last reading > 2 h");
    expect(ruleChipText({ ...rule, comparison: FlagRuleComparison.Below }, "Hours since the last reading", "h")).toBe(
      "Since last reading < 2 h"
    );
  });
});

describe("rule reason lines", () => {
  it("states the sentence, the details, the team and the level, one line each", () => {
    const reason = makeRuleReason({
      source: FlagRuleSource.Team,
      team: { id: "0193b6a0-0000-7000-8000-0000000000b1", name: "Ward 4" },
      coverage: 40,
    });

    expect(ruleReasonLines(reason, NotificationUrgency.Hazard)).toEqual([
      "Time below consensus range: 6.5% in the last 14 days. Rule: above 4%",
      "Limited data: sensor worn 40% of the time",
      "Team: Ward 4",
      "Level: Hazard",
    ]);
  });

  it("states the viewer's own rule with no team line", () => {
    expect(ruleReasonLines(makeRuleReason())).toEqual([
      "Time below consensus range: 6.5% in the last 14 days. Your rule: above 4%",
    ]);
  });
});

describe("rule level words", () => {
  it.each([
    [NotificationUrgency.Info, "Info"],
    [NotificationUrgency.Warn, "Warning"],
    [NotificationUrgency.Hazard, "Hazard"],
    [NotificationUrgency.Urgent, "Urgent"],
    [undefined, null],
  ])("names the %s level %s", (level, word) => {
    expect(ruleLevelWord(level)).toBe(word);
  });
});

describe("rule reason details", () => {
  it("states the own range in the viewer's unit and that it varies by time of day", () => {
    const reason = makeRuleReason({ range: "own", bound: { low: 70, high: 170, variesOverDay: true } });

    glucoseUnits.current = "mg/dl";
    const [mgdl] = ruleReasonDetails(reason);
    glucoseUnits.current = "mmol";
    const [mmol] = ruleReasonDetails(reason);

    expect(mgdl).toMatch(/^Own range 70\D+170 mg\/dL, varies by time of day$/);
    expect(mmol).toMatch(/^Own range 3\.9\D+9\.4 mmol\/L, varies by time of day$/);
  });

  it("states an own range that does not vary with no more", () => {
    expect(ruleReasonDetails(makeRuleReason({ bound: { low: 70, high: 180, variesOverDay: false } }))).toEqual([
      expect.stringMatching(/^Own range 70\D+180 mg\/dL$/),
    ]);
  });

  it("states the sensor coverage of a judgement on too little data", () => {
    expect(ruleReasonDetails(makeRuleReason({ coverage: 14.3 }))).toEqual(["Limited data: sensor worn 14% of the time"]);
  });

  it("never rounds a coverage below the mark up to the mark", () => {
    expect(ruleReasonDetails(makeRuleReason({ coverage: 69.6 }))).toEqual(["Limited data: sensor worn 69% of the time"]);
  });

  it("states nothing more for a consensus figure on enough data", () => {
    expect(ruleReasonDetails(makeRuleReason())).toEqual([]);
  });
});

describe("rule sentences", () => {
  it("says a period rule and a live rule as facts", () => {
    expect(ruleSentence(makeRule(), "Time below consensus range", "%")).toBe(
      "Time below consensus range in the last 14 days is above 4%"
    );
    expect(
      ruleSentence(
        makeRule({ field: "hoursSinceReading", days: undefined, value: 2 }),
        "Hours since the last reading",
        "h"
      )
    ).toBe("Hours since the last reading is above 2 h");
  });

  it("says a glucose rule in the viewer's unit", () => {
    glucoseUnits.current = "mmol";

    expect(
      ruleSentence(makeRule({ field: "mean", comparison: FlagRuleComparison.Below, value: 72 }), "Mean glucose", "mg/dL")
    ).toBe("Mean glucose in the last 14 days is below 4 mmol/L");
  });
});

describe("rule levels and previews", () => {
  it("names each level as a word", () => {
    expect(ruleLevelLabel(NotificationUrgency.Info)).toBe("Information");
    expect(ruleLevelLabel(NotificationUrgency.Warn)).toBe("Warning");
    expect(ruleLevelLabel(NotificationUrgency.Hazard)).toBe("Hazard");
    expect(ruleLevelLabel(NotificationUrgency.Urgent)).toBe("Urgent");
    expect(ruleLevelLabel(undefined)).toBe("Warning");
  });

  it("counts the people a draft flags, and says nothing until one person is checked", () => {
    expect(previewSentence({ flagged: 9, checked: 11, pending: 0, cannotCheck: 0 })).toBe(
      "This rule flags 9 of 11 people."
    );
    expect(previewSentence({ flagged: 0, checked: 1, pending: 0, cannotCheck: 0 })).toBe(
      "This rule flags 0 of 1 person."
    );
    expect(previewSentence({ flagged: 0, checked: 0, pending: 2, cannotCheck: 0 })).toBeNull();
  });

  it("says a count is not complete, and that there is nobody to count", () => {
    expect(previewIncompleteSentence(1)).toBe("The count is not complete. The data of 1 more person did not load.");
    expect(previewIncompleteSentence(4)).toBe("The count is not complete. The data of 4 more people did not load.");
    expect(previewNoPeopleSentence(true)).toBe("This team follows no people that you can see.");
    expect(previewNoPeopleSentence(false)).toBe("You follow no people.");
  });

  it("says whose data is still loading", () => {
    expect(previewPendingSentence(1)).toBe("The data of 1 more person is loading.");
    expect(previewPendingSentence(3)).toBe("The data of 3 more people is loading.");
  });

  it("says who a rule cannot be checked for, of a team's people or the viewer's", () => {
    expect(cannotCheckSentence(2, true)).toBe("Cannot be checked for 2 of the people this team follows that you can see.");
    expect(cannotCheckSentence(2, false)).toBe("Cannot be checked for 2 of the people you follow.");
  });
});
