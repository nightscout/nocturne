import { describe, expect, it } from "vitest";
import {
  FlagRuleComparison,
  FlagRuleSource,
  NotificationUrgency,
  TenantOverviewAttentionKind,
  type TenantOverviewAttention,
} from "@nocturne/api-client";
import { makeRuleReason, ruleAttention } from "./flag-rule-fixtures.js";
import { flagFacts, flagReasons, isMarkedLevel, isStrongLevel } from "./flag-reasons.js";

const ward = { id: "0193b6a0-0000-7000-8000-0000000000b1", name: "Ward 4" };
const staleRule = ruleAttention(
  makeRuleReason({
    dataset: "current_status",
    field: "hoursSinceReading",
    unit: "h",
    value: 5,
    days: undefined,
  })
);
const noReading: TenantOverviewAttention = {
  kind: TenantOverviewAttentionKind.NoRecentReading,
  level: NotificationUrgency.Warn,
  minutesSinceReading: 300,
};

describe("flag reasons", () => {
  it("keeps only the rule reasons, with their levels", () => {
    const below = ruleAttention(makeRuleReason(), NotificationUrgency.Info);
    const alert: TenantOverviewAttention = {
      kind: TenantOverviewAttentionKind.ActiveAlert,
      level: NotificationUrgency.Urgent,
    };

    expect(flagReasons([alert, below])).toEqual([
      { rule: below.rule, level: NotificationUrgency.Info },
    ]);
  });

  it("drops a rule on the hours since the last reading when the fixed no-data reason states it", () => {
    expect(flagReasons([noReading, staleRule])).toEqual([]);
  });

  it("keeps a rule on the hours since the last reading with no fixed reason beside it", () => {
    expect(flagReasons([staleRule])).toHaveLength(1);
  });

  it("reads no reasons as none", () => {
    expect(flagReasons(undefined)).toEqual([]);
    expect(
      flagReasons([{ kind: TenantOverviewAttentionKind.FlagRule, level: NotificationUrgency.Warn }])
    ).toEqual([]);
  });
});

describe("flag facts", () => {
  it("states the same rule held by two teams once, with the higher level, as a team's", () => {
    const facts = flagFacts([
      {
        rule: makeRuleReason({ source: FlagRuleSource.Team, team: ward }),
        level: NotificationUrgency.Info,
      },
      {
        rule: makeRuleReason({
          source: FlagRuleSource.Team,
          team: { id: "0193b6a0-0000-7000-8000-0000000000b2", name: "Clinic" },
        }),
        level: NotificationUrgency.Warn,
      },
    ]);

    expect(facts).toHaveLength(1);
    expect(facts[0]).toMatchObject({ level: NotificationUrgency.Warn, yours: false });
  });

  it("keeps a personal rule apart from a team's rule of another value on the same fact, with its mark", () => {
    const facts = flagFacts([
      {
        rule: makeRuleReason({ ruleValue: 5, source: FlagRuleSource.Team, team: ward }),
        level: NotificationUrgency.Warn,
      },
      { rule: makeRuleReason({ ruleValue: 4 }), level: NotificationUrgency.Warn },
    ]);

    expect(facts.map((fact) => fact.yours)).toEqual([false, true]);
  });

  it("keeps rules of the other comparison apart", () => {
    const facts = flagFacts([
      { rule: makeRuleReason(), level: NotificationUrgency.Warn },
      {
        rule: makeRuleReason({ comparison: FlagRuleComparison.Below }),
        level: NotificationUrgency.Warn,
      },
    ]);

    expect(facts).toHaveLength(2);
  });

  it("marks a fact only the viewer's own rules met as theirs", () => {
    expect(flagFacts([{ rule: makeRuleReason(), level: NotificationUrgency.Warn }])[0].yours).toBe(
      true
    );
  });

  it("keeps one fact over two periods, and a live fact, apart", () => {
    const facts = flagFacts([
      { rule: makeRuleReason({ days: 14 }), level: NotificationUrgency.Warn },
      { rule: makeRuleReason({ days: 1 }), level: NotificationUrgency.Warn },
      { rule: staleRule.rule!, level: undefined },
    ]);

    expect(facts.map((fact) => fact.key)).toEqual([
      "glucose_statistics.timeBelow.14.Above.4",
      "glucose_statistics.timeBelow.1.Above.4",
      "current_status.hoursSinceReading.now.Above.4",
    ]);
  });

  it("keeps the first level when a later rule's is lower", () => {
    const facts = flagFacts([
      { rule: makeRuleReason(), level: NotificationUrgency.Hazard },
      { rule: makeRuleReason({ source: FlagRuleSource.Team, team: ward }), level: undefined },
    ]);

    expect(facts[0]).toMatchObject({ level: NotificationUrgency.Hazard, yours: false });
  });
});

describe("marked levels", () => {
  it.each([
    [undefined, false],
    [NotificationUrgency.Warn, false],
    [NotificationUrgency.Hazard, true],
    [NotificationUrgency.Urgent, true],
  ])("shows the word of a %s rule: %s", (level, marked) => {
    expect(isMarkedLevel(level)).toBe(marked);
  });
});

describe("strong levels", () => {
  it.each([
    [undefined, false],
    [NotificationUrgency.Info, false],
    [NotificationUrgency.Warn, true],
    [NotificationUrgency.Urgent, true],
  ])("states a %s rule with weight: %s", (level, strong) => {
    expect(isStrongLevel(level)).toBe(strong);
  });
});
