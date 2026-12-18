import { afterEach, describe, expect, it } from "vitest";
import {
  FlagFactBandKind,
  FlagFactGlucose,
  FlagRuleComparison,
  FlagRuleSource,
  NotificationUrgency,
} from "@nocturne/api-client";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { BAND_FACTS, FLAG_FACTS, makeRule, makeRuleReason } from "./flag-rule-fixtures.js";
import {
  cannotCheckSentence,
  factShortLabel,
  previewIncompleteSentence,
  previewNoPeopleSentence,
  previewPendingSentence,
  previewSentence,
  ruleChipText,
  ruleLevelLabel,
  ruleReasonDetails,
  ruleReasonLine,
  ruleReasonLines,
  ruleReasonPhrase,
  ruleReasonShort,
  ruleSentence,
  factUnitLabel,
  measureOf,
} from "./flag-rule-text.svelte.js";

const meanReason = makeRuleReason({
  field: "mean",
  label: "Mean glucose",
  unit: "mg/dL",
  glucose: FlagFactGlucose.Level,
  range: undefined,
  value: 180,
  ruleValue: 160,
});

const rateReason = makeRuleReason({
  dataset: "current_status",
  field: "glucoseRate",
  label: "Glucose rate of change",
  unit: "mg/dL/min",
  glucose: FlagFactGlucose.RatePerMinute,
  range: undefined,
  value: -3.5,
  comparison: FlagRuleComparison.Below,
  ruleValue: -2,
  days: undefined,
  from: undefined,
  to: undefined,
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
      ruleReasonPhrase(
        makeRuleReason({ source: FlagRuleSource.Team, team, comparison: FlagRuleComparison.Below })
      )
    ).toBe("Time below consensus range: 6.5% in the last 14 days. Rule: below 4%");
    expect(
      ruleReasonPhrase(makeRuleReason({ source: FlagRuleSource.Team, team, days: undefined }))
    ).toBe("Time below consensus range: 6.5%. Rule: above 4%");
  });

  it("states a glucose figure and the rule's value in mg/dL", () => {
    glucoseUnits.current = "mg/dl";

    expect(ruleReasonPhrase(meanReason)).toBe(
      "Mean glucose: 180 mg/dL in the last 14 days. Your rule: above 160 mg/dL"
    );
  });

  it("states a glucose figure and the rule's value in mmol/L", () => {
    glucoseUnits.current = "mmol";

    expect(ruleReasonPhrase(meanReason)).toBe(
      "Mean glucose: 10.0 mmol/L in the last 14 days. Your rule: above 8.9 mmol/L"
    );
  });

  it("states a glucose rate and the rule's value in mg/dL per minute", () => {
    glucoseUnits.current = "mg/dl";

    expect(ruleReasonPhrase(rateReason)).toBe(
      "Glucose rate of change: -3.5 mg/dL per minute. Your rule: below -2 mg/dL per minute"
    );
  });

  it("states a glucose rate and the rule's value in mmol/L per minute", () => {
    glucoseUnits.current = "mmol";

    expect(ruleReasonPhrase(rateReason)).toBe(
      "Glucose rate of change: -0.19 mmol/L per minute. Your rule: below -0.11 mmol/L per minute"
    );
  });

  it("converts what the API says is glucose, not what its unit reads", () => {
    glucoseUnits.current = "mmol";

    expect(
      ruleReasonPhrase({
        ...meanReason,
        glucose: FlagFactGlucose.None,
        days: undefined,
      })
    ).toBe("Mean glucose: 180 mg/dL. Your rule: above 160 mg/dL");
    expect(
      ruleReasonPhrase({
        ...meanReason,
        unit: "units",
        glucose: FlagFactGlucose.Level,
        days: undefined,
      })
    ).toBe("Mean glucose: 10.0 mmol/L. Your rule: above 8.9 mmol/L");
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
    expect(
      ruleReasonPhrase(makeRuleReason({ days: 1, comparison: FlagRuleComparison.Below }))
    ).toBe("Time below consensus range: 6.5% in the last 1 day. Your rule: below 4%");
  });
});

describe("short rule reasons", () => {
  it.each([
    ["timeInRangePercent", 43, "TIR 43% (14 days)"],
    ["timeBelow", 6.2, "Below range 6.2% (14 days)"],
    ["timeVeryLow", 1.5, "Below 54 1.5% (14 days)"],
    ["timeAbove", 30, "Above range 30% (14 days)"],
    ["timeVeryHigh", 12, "Above 250 12% (14 days)"],
    ["timeInOwnRange", 50, "In own range 50% (14 days)"],
    ["timeBelowOwnRange", 5, "Below own range 5% (14 days)"],
    ["timeAboveOwnRange", 40, "Above own range 40% (14 days)"],
  ])("names the band of %s by its edge or its range, with the period", (field, value, short) => {
    const fact = BAND_FACTS[field];

    expect(
      ruleReasonShort(
        makeRuleReason({
          field,
          label: fact.field.label,
          value,
          band: undefined,
        }),
        fact
      )
    ).toBe(short);
  });

  it.each([
    ["timeBelow", { toMgdl: 63 }, "Below 63 5% (14 days)"],
    ["timeAbove", { fromMgdl: 140 }, "Above 140 5% (14 days)"],
    ["timeInRangePercent", { fromMgdl: 63, toMgdl: 140 }, "TIR 5% (14 days)"],
  ])(
    "names a consensus band of %s by the edges of the person's own target group that the reason carries",
    (field, band, short) => {
      const fact = BAND_FACTS[field];

      expect(
        ruleReasonShort(makeRuleReason({ field, label: fact.field.label, value: 5, band }), fact)
      ).toBe(short);
    }
  );

  it("names a fact with no band, or not in the catalogue, by its own label", () => {
    expect(
      ruleReasonShort(makeRuleReason({ field: "cv", label: "CV", value: 38 }), FLAG_FACTS[2])
    ).toBe("CV 38% (14 days)");
    expect(ruleReasonShort(makeRuleReason({ value: 2 }), undefined)).toBe(
      "Time below consensus range 2% (14 days)"
    );
  });

  it("states one fact over two periods as two figures, each with its period", () => {
    expect(ruleReasonShort(makeRuleReason({ value: 2, days: 1 }), FLAG_FACTS[0])).toBe(
      "Below 70 2% (1 day)"
    );
    expect(ruleReasonShort(makeRuleReason({ value: 6.2, days: 14 }), FLAG_FACTS[0])).toBe(
      "Below 70 6.2% (14 days)"
    );
  });

  it("states a flag list line as the short phrase, then the rule, and whose only for the viewer's own", () => {
    const team = { id: "0193b6a0-0000-7000-8000-0000000000b1", name: "Ward 4" };
    const tir = makeRuleReason({
      field: "timeInRangePercent",
      value: 43.6,
      comparison: FlagRuleComparison.Below,
      ruleValue: 50,
    });

    expect(
      ruleReasonLine({ ...tir, source: FlagRuleSource.Team, team }, BAND_FACTS.timeInRangePercent)
    ).toBe("TIR 43.6% (14 days). Rule: below 50%");
    expect(ruleReasonLine(makeRuleReason(), FLAG_FACTS[0])).toBe(
      "Below 70 6.5% (14 days). Your rule: above 4%"
    );
  });

  it("names a live fact by its label, with no period", () => {
    const reason = makeRuleReason({
      dataset: "current_status",
      field: "hoursSinceReading",
      label: "Hours since the last reading",
      unit: "h",
      value: 3,
      days: undefined,
    });

    expect(ruleReasonShort(reason, FLAG_FACTS[3])).toBe("Hours since the last reading 3 h");
  });

  it("names a glucose edge in the viewer's unit to one place, and a glucose figure in it", () => {
    glucoseUnits.current = "mmol";

    expect(
      ruleReasonShort(
        makeRuleReason({
          field: "timeVeryHigh",
          value: 30,
          band: { fromMgdl: 250 },
        }),
        BAND_FACTS.timeVeryHigh
      )
    ).toBe("Above 13.9 30% (14 days)");
    expect(
      ruleReasonShort(
        makeRuleReason({
          field: "timeVeryLow",
          value: 1,
          band: { toMgdl: 54 },
        }),
        BAND_FACTS.timeVeryLow
      )
    ).toBe("Below 3.0 1% (14 days)");
    expect(ruleReasonShort(meanReason, FLAG_FACTS[2])).toBe("Mean glucose 10.0 mmol/L (14 days)");
    expect(
      ruleReasonShort(
        makeRuleReason({
          field: "timeVeryLow",
          value: 1,
          band: { toMgdl: 54 },
        }),
        BAND_FACTS.timeVeryLow
      )
    ).toBe("Below 3.0 1% (14 days)");
    expect(ruleReasonShort(meanReason, FLAG_FACTS[2])).toBe("Mean glucose 10.0 mmol/L (14 days)");
    expect(ruleReasonShort(meanReason, FLAG_FACTS[2])).toBe("Mean glucose 10.0 mmol/L (14 days)");
  });

  it("keeps the label of a band whose kind this build does not know", () => {
    const fact = { band: { kind: "nearRange" as FlagFactBandKind, fromMgdl: 60 } };

    expect(factShortLabel(fact, "Time near range")).toBe("Time near range");
  });

  it("names a consensus band with no fixed edge by its band, since the edges follow each person's target group", () => {
    const named = (kind: FlagFactBandKind) =>
      factShortLabel({ range: "consensus", band: { kind } }, "label");

    expect(named(FlagFactBandKind.InRange)).toBe("TIR");
    expect(named(FlagFactBandKind.Below)).toBe("Below range");
    expect(named(FlagFactBandKind.Above)).toBe("Above range");
  });

  it("names an own range band as the own range", () => {
    const named = (kind: FlagFactBandKind) =>
      factShortLabel({ range: "own", band: { kind } }, "label");

    expect(named(FlagFactBandKind.InRange)).toBe("In own range");
    expect(named(FlagFactBandKind.Below)).toBe("Below own range");
    expect(named(FlagFactBandKind.Above)).toBe("Above own range");
  });
});

describe("rule chips", () => {
  it("states a period rule's short name, comparison, value and period", () => {
    expect(
      ruleChipText(
        makeRule({ field: "timeInRangePercent", comparison: FlagRuleComparison.Below, value: 50 }),
        BAND_FACTS.timeInRangePercent,
        "Time in consensus range"
      )
    ).toBe("TIR < 50% · 14 days");
    expect(ruleChipText(makeRule(), FLAG_FACTS[0], "Time below consensus range")).toBe(
      "Below range > 4% · 14 days"
    );
  });

  it("states a live rule with no period", () => {
    const rule = makeRule({
      dataset: "current_status",
      field: "hoursSinceReading",
      days: undefined,
      value: 2,
    });

    expect(ruleChipText(rule, FLAG_FACTS[3], "Hours since the last reading")).toBe(
      "Hours since the last reading > 2 h"
    );
    expect(
      ruleChipText(
        { ...rule, comparison: FlagRuleComparison.Below },
        FLAG_FACTS[3],
        "Hours since the last reading"
      )
    ).toBe("Hours since the last reading < 2 h");
  });

  it("states a glucose rate rule's value in the viewer's unit per minute", () => {
    glucoseUnits.current = "mmol";
    const rule = makeRule({
      dataset: "current_status",
      field: "glucoseRate",
      days: undefined,
      comparison: FlagRuleComparison.Below,
      value: -2,
    });

    expect(ruleChipText(rule, FLAG_FACTS[4], "Glucose rate of change")).toBe(
      "Glucose rate of change < -0.11 mmol/L per minute"
    );
  });

  it("states a glucose rule's value in the viewer's unit, and a rule of an unknown fact by its label", () => {
    glucoseUnits.current = "mmol";

    expect(
      ruleChipText(makeRule({ field: "mean", value: 180 }), FLAG_FACTS[2], "Mean glucose")
    ).toBe("Mean glucose > 10.0 mmol/L · 14 days");
    expect(ruleChipText(makeRule({ field: "gone" }), undefined, "gone")).toBe("gone > 4 · 14 days");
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

  it("states no level for a flag the row marks with none", () => {
    expect(ruleReasonLines(makeRuleReason(), NotificationUrgency.Warn)).toEqual([
      "Time below consensus range: 6.5% in the last 14 days. Your rule: above 4%",
    ]);
    expect(ruleReasonLines(makeRuleReason(), NotificationUrgency.Urgent)).toContain(
      "Level: Urgent"
    );
  });

  it("states the viewer's own rule with no team line", () => {
    expect(ruleReasonLines(makeRuleReason())).toEqual([
      "Time below consensus range: 6.5% in the last 14 days. Your rule: above 4%",
    ]);
  });
});

describe("rule reason details", () => {
  it("states the own range in the viewer's unit and that it varies by time of day", () => {
    const reason = makeRuleReason({
      range: "own",
      bound: { low: 70, high: 170, variesOverDay: true },
    });

    glucoseUnits.current = "mg/dl";
    const [mgdl] = ruleReasonDetails(reason);
    glucoseUnits.current = "mmol";
    const [mmol] = ruleReasonDetails(reason);

    expect(mgdl).toMatch(/^Own range 70\D+170 mg\/dL, varies by time of day$/);
    expect(mmol).toMatch(/^Own range 3\.9\D+9\.4 mmol\/L, varies by time of day$/);
  });

  it("states an own range that does not vary with no more", () => {
    expect(
      ruleReasonDetails(makeRuleReason({ bound: { low: 70, high: 180, variesOverDay: false } }))
    ).toEqual([expect.stringMatching(/^Own range 70\D+180 mg\/dL$/)]);
  });

  it("states the sensor coverage of a judgement on too little data", () => {
    expect(ruleReasonDetails(makeRuleReason({ coverage: 14.3 }))).toEqual([
      "Limited data: sensor worn 14% of the time",
    ]);
  });

  it("never rounds a coverage below the mark up to the mark", () => {
    expect(ruleReasonDetails(makeRuleReason({ coverage: 69.6 }))).toEqual([
      "Limited data: sensor worn 69% of the time",
    ]);
  });

  it("states nothing more for a consensus figure on enough data", () => {
    expect(ruleReasonDetails(makeRuleReason())).toEqual([]);
  });
});

describe("rule sentences", () => {
  it("says a period rule and a live rule as facts", () => {
    expect(ruleSentence(makeRule(), "Time below consensus range", { unit: "%" })).toBe(
      "Time below consensus range in the last 14 days is above 4%"
    );
    expect(
      ruleSentence(
        makeRule({ field: "hoursSinceReading", days: undefined, value: 2 }),
        "Hours since the last reading",
        { unit: "h" }
      )
    ).toBe("Hours since the last reading is above 2 h");
  });

  it("says a glucose rule in the viewer's unit", () => {
    glucoseUnits.current = "mmol";

    expect(
      ruleSentence(
        makeRule({
          field: "mean",
          comparison: FlagRuleComparison.Below,
          value: 72,
        }),
        "Mean glucose",
        {
          unit: "mg/dL",
          glucose: FlagFactGlucose.Level,
        }
      )
    ).toBe("Mean glucose in the last 14 days is below 4.0 mmol/L");
  });
});

describe("rule sentences of a glucose rate", () => {
  it("says the rule's value in the viewer's unit per minute", () => {
    const rule = makeRule({
      field: "glucoseRate",
      days: undefined,
      comparison: FlagRuleComparison.Below,
      value: -2,
    });
    const measure = measureOf(FLAG_FACTS[4]);

    glucoseUnits.current = "mg/dl";
    expect(ruleSentence(rule, "Glucose rate of change", measure)).toBe(
      "Glucose rate of change is below -2 mg/dL per minute"
    );
    glucoseUnits.current = "mmol";
    expect(ruleSentence(rule, "Glucose rate of change", measure)).toBe(
      "Glucose rate of change is below -0.11 mmol/L per minute"
    );
  });
});

describe("the unit a fact is entered in", () => {
  it("is the viewer's glucose unit for a level, per minute for a rate, and the fact's own otherwise", () => {
    glucoseUnits.current = "mmol";

    expect(factUnitLabel(measureOf(FLAG_FACTS[2]))).toBe("mmol/L");
    expect(factUnitLabel(measureOf(FLAG_FACTS[4]))).toBe("mmol/L/min");
    expect(factUnitLabel(measureOf(FLAG_FACTS[3]))).toBe("h");
    expect(factUnitLabel(undefined)).toBeNull();
  });
});

describe("rule levels and previews", () => {
  it("names each level as a word", () => {
    expect(ruleLevelLabel(NotificationUrgency.Info)).toBe("Information");
    expect(ruleLevelLabel(NotificationUrgency.Warn)).toBe("Warning");
    expect(ruleLevelLabel(NotificationUrgency.Hazard)).toBe("Hazard");
    expect(ruleLevelLabel(NotificationUrgency.Urgent)).toBe("Urgent");
    expect(ruleLevelLabel(undefined)).toBe("Warning");
    expect(ruleLevelLabel(null)).toBe("Warning");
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
    expect(previewIncompleteSentence(1)).toBe(
      "The count is not complete. The data of 1 more person did not load."
    );
    expect(previewIncompleteSentence(4)).toBe(
      "The count is not complete. The data of 4 more people did not load."
    );
    expect(previewNoPeopleSentence(true)).toBe("This team follows no people that you can see.");
    expect(previewNoPeopleSentence(false)).toBe("You follow no people.");
  });

  it("says whose data is still loading", () => {
    expect(previewPendingSentence(1)).toBe("The data of 1 more person is loading.");
    expect(previewPendingSentence(3)).toBe("The data of 3 more people is loading.");
  });

  it("says who a rule cannot be checked for, of a team's people or the viewer's", () => {
    expect(cannotCheckSentence(2, true)).toBe(
      "Cannot be checked for 2 of the people this team follows that you can see."
    );
    expect(cannotCheckSentence(2, false)).toBe("Cannot be checked for 2 of the people you follow.");
  });
});
