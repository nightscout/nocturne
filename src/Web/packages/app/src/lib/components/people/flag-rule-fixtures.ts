import {
  FlagFactBandKind,
  FlagFactGlucose,
  FlagRuleComparison,
  FlagRuleSource,
  NotificationUrgency,
  type CustomReportFlagFact,
  type CustomReportFlagFactBand,
  type FlagRule,
  type FlagRulePreset,
  type TenantOverviewAttention,
  type TenantOverviewRuleReason,
  TenantOverviewAttentionKind,
} from "@nocturne/api-client";

function fact(
  dataset: string,
  name: string,
  label: string,
  unit: string | undefined,
  maxDays: number | undefined,
  range?: string,
  band?: CustomReportFlagFactBand,
  glucose: FlagFactGlucose = FlagFactGlucose.None
): CustomReportFlagFact {
  return {
    dataset,
    field: {
      name,
      label,
      kind: "number",
      unit,
      description: label,
      permitted: true,
      setting: false,
    },
    kind: maxDays == null ? "live" : "period",
    range,
    scopes: [],
    maxDays,
    glucose,
    band,
  };
}

/**
 * The facts the editor tests offer: a consensus and an own range figure, a glucose level, a live
 * fact and a glucose rate.
 */
export const FLAG_FACTS: CustomReportFlagFact[] = [
  fact("glucose_statistics", "timeBelow", "Time below consensus range", "%", 90, "consensus", {
    kind: FlagFactBandKind.Below,
  }),
  fact("glucose_statistics", "timeBelowOwnRange", "Time below own range", "%", 90, "own", {
    kind: FlagFactBandKind.Below,
  }),
  fact(
    "glucose_statistics",
    "mean",
    "Mean glucose",
    "mg/dL",
    90,
    undefined,
    undefined,
    FlagFactGlucose.Level
  ),
  fact("current_status", "hoursSinceReading", "Hours since the last reading", "h", undefined),
  fact(
    "current_status",
    "glucoseRate",
    "Glucose rate of change",
    "mg/dL/min",
    undefined,
    undefined,
    undefined,
    FlagFactGlucose.RatePerMinute
  ),
];

/**
 * Every glucose band fact, keyed by field, with the edges the API gives the consensus bands that no
 * target group changes.
 */
export const BAND_FACTS: Record<string, CustomReportFlagFact> = Object.fromEntries(
  [
    fact(
      "glucose_statistics",
      "timeInRangePercent",
      "Time in consensus range",
      "%",
      90,
      "consensus",
      {
        kind: FlagFactBandKind.InRange,
      }
    ),
    FLAG_FACTS[0],
    fact("glucose_statistics", "timeVeryLow", "Time very low", "%", 90, "consensus", {
      kind: FlagFactBandKind.VeryLow,
      toMgdl: 54,
    }),
    fact("glucose_statistics", "timeAbove", "Time above consensus range", "%", 90, "consensus", {
      kind: FlagFactBandKind.Above,
    }),
    fact("glucose_statistics", "timeVeryHigh", "Time very high", "%", 90, "consensus", {
      kind: FlagFactBandKind.VeryHigh,
      fromMgdl: 250,
    }),
    fact("glucose_statistics", "timeInOwnRange", "Time in own range", "%", 90, "own", {
      kind: FlagFactBandKind.InRange,
    }),
    FLAG_FACTS[1],
    fact("glucose_statistics", "timeAboveOwnRange", "Time above own range", "%", 90, "own", {
      kind: FlagFactBandKind.Above,
    }),
  ].map((band) => [band.field.name, band])
);

export const FLAG_PRESETS: FlagRulePreset[] = [
  {
    dataset: "glucose_statistics",
    field: "timeBelow",
    days: 14,
    comparison: FlagRuleComparison.Above,
    value: 4,
  },
  {
    dataset: "current_status",
    field: "hoursSinceReading",
    days: undefined,
    comparison: FlagRuleComparison.Above,
    value: 2,
  },
];

export function makeRule(overrides: Partial<FlagRule> = {}): FlagRule {
  return {
    id: "00000000-0000-7000-8000-000000000001",
    dataset: "glucose_statistics",
    field: "timeBelow",
    days: 14,
    comparison: FlagRuleComparison.Above,
    value: 4,
    level: NotificationUrgency.Warn,
    createdAt: "2026-11-27T00:00:00Z",
    updatedAt: "2026-11-27T00:00:00Z",
    ...overrides,
  };
}

export function makeRuleReason(
  overrides: Partial<TenantOverviewRuleReason> = {}
): TenantOverviewRuleReason {
  return {
    ruleId: "00000000-0000-7000-8000-000000000001",
    source: FlagRuleSource.Yours,
    dataset: "glucose_statistics",
    field: "timeBelow",
    label: "Time below consensus range",
    unit: "%",
    glucose: FlagFactGlucose.None,
    range: "consensus",
    value: 6.5,
    comparison: FlagRuleComparison.Above,
    ruleValue: 4,
    days: 14,
    from: "2026-11-13T00:00:00Z",
    to: "2026-11-27T00:00:00Z",
    band: { toMgdl: 70 },
    ...overrides,
  };
}

export function ruleAttention(
  rule: TenantOverviewRuleReason,
  level: NotificationUrgency = NotificationUrgency.Warn
): TenantOverviewAttention {
  return { kind: TenantOverviewAttentionKind.FlagRule, level, rule };
}

/**
 * A loaded fact catalogue as `getFlagRuleFacts` returns it: every band, a glucose figure and a live
 * fact.
 */
export function flagRuleFactsQuery() {
  return {
    current: {
      presets: FLAG_PRESETS,
      facts: [...Object.values(BAND_FACTS), FLAG_FACTS[2], FLAG_FACTS[3]],
    },
    error: undefined,
    refresh: async () => {},
  };
}
