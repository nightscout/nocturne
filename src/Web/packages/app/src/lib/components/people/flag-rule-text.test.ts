import { afterEach, describe, expect, it } from "vitest";
import { FlagRuleComparison, FlagRuleSource } from "@nocturne/api-client";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { makeRule, makeRuleReason } from "./flag-rule-fixtures.js";
import {
  factShortLabel,
  ruleChipText,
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
    ["timeInRangePercent", 43, "TIR 43%"],
    ["timeBelow", 6.2, "Below 70 6.2%"],
    ["timeVeryLow", 1.5, "Below 54 1.5%"],
    ["timeAbove", 30, "Above 180 30%"],
    ["timeVeryHigh", 12, "Above 250 12%"],
    ["timeInOwnRange", 50, "In own range 50%"],
    ["timeBelowOwnRange", 5, "Below own range 5%"],
    ["timeAboveOwnRange", 40, "Above own range 40%"],
    ["sensorWornPercent", 61, "Wear 61%"],
    ["cv", 38, "Time below consensus range 38%"],
  ])("names %s by its short name", (field, value, short) => {
    expect(ruleReasonShort(makeRuleReason({ field, value }))).toBe(short);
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

    expect(ruleReasonShort(makeRuleReason({ value: 6.2 }))).toBe("Below 3.9 6.2%");
    expect(ruleReasonShort(meanReason)).toBe("Mean 10 mmol/L");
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
  it("states the sentence, the details and the team, one line each", () => {
    const reason = makeRuleReason({
      source: FlagRuleSource.Team,
      team: { id: "0193b6a0-0000-7000-8000-0000000000b1", name: "Ward 4" },
      coverage: 40,
    });

    expect(ruleReasonLines(reason)).toEqual([
      "Time below consensus range: 6.5% in the last 14 days. Rule: above 4%",
      "Sensor worn 40% of the time",
      "Team: Ward 4",
    ]);
  });

  it("states the viewer's own rule with no team line", () => {
    expect(ruleReasonLines(makeRuleReason())).toEqual([
      "Time below consensus range: 6.5% in the last 14 days. Your rule: above 4%",
    ]);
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
    expect(ruleReasonDetails(makeRuleReason({ coverage: 14.3 }))).toEqual(["Sensor worn 14% of the time"]);
  });

  it("never rounds a coverage below the mark up to the mark", () => {
    expect(ruleReasonDetails(makeRuleReason({ coverage: 69.6 }))).toEqual(["Sensor worn 69% of the time"]);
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
