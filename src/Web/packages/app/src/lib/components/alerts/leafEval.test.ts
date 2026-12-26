import { describe, it, expect } from "vitest";
import {
  AlertConditionType,
  type AlertRuleResponse,
  type LeafTransitionLog as ApiLeafTransitionLog,
} from "@nocturne/api-client";
import { assignLeafIds, LeafTransitionLog, RuleTruths } from "./leafEval";
import { nodeFromApi, toAlertConditionType, type ConditionNode } from "./types";

// Lightweight builders. We bypass the editor's defaultPayload helpers so each
// test owns the exact tree shape; uids are stable strings to make ID lookups
// readable in assertions.
let uidSeq = 0;
function uid(): string {
  return `u${++uidSeq}`;
}

function leaf(type: ConditionNode["type"] = "threshold"): ConditionNode {
  return { type, _uid: uid() };
}

function and(...children: ConditionNode[]): ConditionNode {
  return {
    type: "composite",
    _uid: uid(),
    composite: { operator: "and", conditions: children },
  };
}

function or(...children: ConditionNode[]): ConditionNode {
  return {
    type: "composite",
    _uid: uid(),
    composite: { operator: "or", conditions: children },
  };
}

function not(child: ConditionNode): ConditionNode {
  return { type: "not", _uid: uid(), not: { child } };
}

function sustained(minutes: number, child: ConditionNode): ConditionNode {
  return {
    type: "sustained",
    _uid: uid(),
    sustained: { minutes, child },
  };
}

function alertState(
  alertId: string,
  state: "firing" | "delivered" | "unacknowledged" | "acknowledged" = "firing",
  forMinutes?: number
): ConditionNode {
  return {
    type: "alert_state",
    _uid: uid(),
    alert_state: { alert_id: alertId, state, for_minutes: forMinutes },
  };
}

function makeRule(id: string, condition: ConditionNode): AlertRuleResponse {
  return {
    id,
    name: id,
    conditionType: toAlertConditionType(condition.type),
    conditionParams: condition[condition.type],
  };
}

/** Every rule evaluated once a minute for two hours, for a test that is not about when. */
const everyMinute: Record<string, number[]> = new Proxy(
  {},
  { get: () => Array.from({ length: 121 }, (_, i) => i * 60_000) }
);

function logFrom(
  entries: Array<{ ruleId: string; leafId: number; points: Array<[number, boolean | undefined]> }>,
  evaluations = everyMinute
): LeafTransitionLog {
  const byRule: Record<string, ApiLeafTransitionLog[]> = {};
  for (const e of entries) {
    (byRule[e.ruleId] ??= []).push({
      leafId: e.leafId,
      points: e.points.map(([atMs, value]) =>
        value === undefined ? { atMs, value: false, unknown: true } : { atMs, value }
      ),
    });
  }
  return new LeafTransitionLog(byRule, evaluations);
}

describe("assignLeafIds", () => {
  it("assigns id 0 to a single leaf", () => {
    const root = leaf("threshold");
    const ids = assignLeafIds(root);
    expect(ids.size).toBe(1);
    expect(ids.get(root._uid!)).toBe(0);
  });

  it("assigns sequential ids to AND of two leaves in source order", () => {
    const a = leaf("threshold");
    const b = leaf("trend");
    const root = and(a, b);
    const ids = assignLeafIds(root);
    expect(ids.size).toBe(2);
    expect(ids.get(a._uid!)).toBe(0);
    expect(ids.get(b._uid!)).toBe(1);
  });

  it("assigns ids to inner leaves only when wrapped in NOT", () => {
    const inner = leaf("threshold");
    const wrapped = not(inner);
    const a = leaf("trend");
    const root = and(wrapped, a);
    const ids = assignLeafIds(root);
    expect(ids.size).toBe(2);
    expect(ids.has(wrapped._uid!)).toBe(false);
    expect(ids.get(inner._uid!)).toBe(0);
    expect(ids.get(a._uid!)).toBe(1);
  });

  it("assigns ids to inner leaves only when wrapped in sustained", () => {
    const inner = leaf("threshold");
    const wrapped = sustained(5, inner);
    const ids = assignLeafIds(wrapped);
    expect(ids.size).toBe(1);
    expect(ids.has(wrapped._uid!)).toBe(false);
    expect(ids.get(inner._uid!)).toBe(0);
  });

  it("DFS pre-order: AND(a, OR(b, c)) → a=0, b=1, c=2", () => {
    const a = leaf("threshold");
    const b = leaf("trend");
    const c = leaf("iob");
    const root = and(a, or(b, c));
    const ids = assignLeafIds(root);
    expect(ids.get(a._uid!)).toBe(0);
    expect(ids.get(b._uid!)).toBe(1);
    expect(ids.get(c._uid!)).toBe(2);
  });

  it("returns empty map for a tree with no leaves (empty composite)", () => {
    const root: ConditionNode = {
      type: "composite",
      _uid: uid(),
      composite: { operator: "and", conditions: [] },
    };
    expect(assignLeafIds(root).size).toBe(0);
  });
});

describe("LeafTransitionLog.valueAt", () => {
  it("returns undefined before the first point", () => {
    const log = logFrom([{ ruleId: "r", leafId: 0, points: [[1000, true]] }]);
    expect(log.valueAt("r", 0, 999)).toBeUndefined();
    expect(log.valueAt("r", 0, 1000)).toBe(true);
    expect(log.valueAt("r", 0, 2000)).toBe(true);
  });

  it("walks a multi-point sequence correctly", () => {
    const log = logFrom([
      {
        ruleId: "r",
        leafId: 0,
        points: [
          [0, false],
          [500, true],
          [1000, false],
        ],
      },
    ]);
    expect(log.valueAt("r", 0, 0)).toBe(false);
    expect(log.valueAt("r", 0, 499)).toBe(false);
    expect(log.valueAt("r", 0, 500)).toBe(true);
    expect(log.valueAt("r", 0, 999)).toBe(true);
    expect(log.valueAt("r", 0, 1000)).toBe(false);
    expect(log.valueAt("r", 0, 2000)).toBe(false);
  });

  it("returns undefined for unknown (ruleId, leafId)", () => {
    const log = logFrom([{ ruleId: "r", leafId: 0, points: [[0, true]] }]);
    expect(log.valueAt("missing", 0, 0)).toBeUndefined();
    expect(log.valueAt("r", 99, 0)).toBeUndefined();
  });

  it("binary-searches a 1000-point sequence correctly", () => {
    const points: Array<[number, boolean]> = [];
    for (let i = 0; i < 1000; i++) {
      points.push([i * 10, i % 2 === 0]);
    }
    const log = logFrom([{ ruleId: "r", leafId: 0, points }]);
    expect(log.valueAt("r", 0, 0)).toBe(true);
    expect(log.valueAt("r", 0, 9)).toBe(true);
    expect(log.valueAt("r", 0, 10)).toBe(false);
    // 4995 falls in idx 499 (atMs=4990); 499 is odd → false
    expect(log.valueAt("r", 0, 4995)).toBe(false);
    // idx 500 -> at 5000, even -> true
    expect(log.valueAt("r", 0, 5000)).toBe(true);
    // idx 999 -> at 9990, odd -> false
    expect(log.valueAt("r", 0, 9990)).toBe(false);
    // past last point still resolves to last point's value
    expect(log.valueAt("r", 0, 99999)).toBe(false);
    expect(log.valueAt("r", 0, -1)).toBeUndefined();
  });

  it("sorts unsorted point input on construction", () => {
    const log = new LeafTransitionLog(
      {
        r: [
          {
            leafId: 0,
            points: [
              { atMs: 1000, value: false },
              { atMs: 0, value: true },
              { atMs: 500, value: false },
            ],
          },
        ],
      },
      {}
    );
    expect(log.valueAt("r", 0, 0)).toBe(true);
    expect(log.valueAt("r", 0, 500)).toBe(false);
    expect(log.valueAt("r", 0, 1000)).toBe(false);
  });
});

describe("RuleTruths", () => {
  // Tests construct rules from a single ConditionNode they already have, so we
  // stash the source tree on the rule itself for reconstruction. Production
  // callers pass the already-parsed editor tree directly.
  const sourceTrees = new Map<string, ConditionNode>();

  function rule(id: string, condition: ConditionNode): AlertRuleResponse {
    sourceTrees.set(id, condition);
    return makeRule(id, condition);
  }

  function compose(
    r: AlertRuleResponse,
    log: LeafTransitionLog,
    atMs: number,
    extra?: { rules?: AlertRuleResponse[]; disabled?: ReadonlySet<string> }
  ): boolean {
    const rules = [r, ...(extra?.rules ?? [])];
    const treeByRule = new Map<string, ConditionNode>();
    const leafIdsByRule = new Map<string, Map<string, number>>();
    for (const x of rules) {
      const tree = sourceTrees.get(x.id!);
      if (!tree) continue;
      treeByRule.set(x.id!, tree);
      leafIdsByRule.set(x.id!, assignLeafIds(tree));
    }
    const truths = new RuleTruths({
      rules,
      treeByRule,
      leafIdsByRule,
      log,
      disabledRuleIds: extra?.disabled ?? new Set(),
    });
    return truths.at(treeByRule.get(r.id!)!, atMs) === true;
  }

  it("AND: both true → true, one false → false", () => {
    const a = leaf("threshold");
    const b = leaf("trend");
    const r = rule("r1", and(a, b));
    const log = logFrom([
      { ruleId: "r1", leafId: 0, points: [[0, true]] },
      { ruleId: "r1", leafId: 1, points: [[0, true]] },
    ]);
    expect(compose(r, log, 100)).toBe(true);

    const log2 = logFrom([
      { ruleId: "r1", leafId: 0, points: [[0, true]] },
      { ruleId: "r1", leafId: 1, points: [[0, false]] },
    ]);
    expect(compose(r, log2, 100)).toBe(false);
  });

  it("tracker_age composes as an ordinary leaf from the transition log", () => {
    // The leaf's truth comes entirely from the backend-emitted log — the
    // composer has no tracker-specific handling.
    const a = leaf("tracker_age");
    const r = rule("rt", and(a));
    const log = logFrom([{ ruleId: "rt", leafId: 0, points: [[0, true]] }]);
    expect(compose(r, log, 100)).toBe(true);

    const log2 = logFrom([{ ruleId: "rt", leafId: 0, points: [[0, false]] }]);
    expect(compose(r, log2, 100)).toBe(false);
  });

  it("OR: any true → true, all false → false", () => {
    const a = leaf("threshold");
    const b = leaf("trend");
    const r = rule("r2", or(a, b));
    const log = logFrom([
      { ruleId: "r2", leafId: 0, points: [[0, false]] },
      { ruleId: "r2", leafId: 1, points: [[0, true]] },
    ]);
    expect(compose(r, log, 100)).toBe(true);

    const log2 = logFrom([
      { ruleId: "r2", leafId: 0, points: [[0, false]] },
      { ruleId: "r2", leafId: 1, points: [[0, false]] },
    ]);
    expect(compose(r, log2, 100)).toBe(false);
  });

  it("NOT: inverts child", () => {
    const inner = leaf("threshold");
    const r = rule("r3", and(not(inner)));
    const log = logFrom([{ ruleId: "r3", leafId: 0, points: [[0, false]] }]);
    expect(compose(r, log, 100)).toBe(true);

    const log2 = logFrom([{ ruleId: "r3", leafId: 0, points: [[0, true]] }]);
    expect(compose(r, log2, 100)).toBe(false);
  });

  it("sustained: true for 10min satisfies 5min requirement", () => {
    const inner = leaf("threshold");
    const r = rule("r4", and(sustained(5, inner)));
    // leaf became true at t=0, query at t=10min
    const log = logFrom([{ ruleId: "r4", leafId: 0, points: [[0, true]] }]);
    const tenMin = 10 * 60_000;
    expect(compose(r, log, tenMin)).toBe(true);
  });

  it("sustained: true for 3min fails 5min requirement", () => {
    const inner = leaf("threshold");
    const r = rule("r5", and(sustained(5, inner)));
    // leaf flipped true 3 minutes before query
    const queryAt = 100 * 60_000;
    const flipAt = queryAt - 3 * 60_000;
    const log = logFrom([
      {
        ruleId: "r5",
        leafId: 0,
        points: [
          [0, false],
          [flipAt, true],
        ],
      },
    ]);
    expect(compose(r, log, queryAt)).toBe(false);
  });

  it("alert_state: cross-rule reference composes referenced rule's truth", () => {
    const xLeaf = leaf("threshold");
    const x = rule("X", and(xLeaf));
    const y = rule("Y", and(alertState("X")));
    const log = logFrom([{ ruleId: "X", leafId: 0, points: [[0, true]] }]);
    expect(compose(y, log, 100, { rules: [x] })).toBe(true);

    const log2 = logFrom([{ ruleId: "X", leafId: 0, points: [[0, false]] }]);
    expect(compose(y, log2, 100, { rules: [x] })).toBe(false);
  });

  it("alert_state: disabled referenced rule resolves to false", () => {
    const xLeaf = leaf("threshold");
    const x = rule("Xd", and(xLeaf));
    const y = rule("Yd", and(alertState("Xd")));
    const log = logFrom([{ ruleId: "Xd", leafId: 0, points: [[0, true]] }]);
    expect(compose(y, log, 100, { rules: [x], disabled: new Set(["Xd"]) })).toBe(false);
  });

  it("alert_state: missing referenced rule resolves to false", () => {
    const y = rule("Ym", and(alertState("does-not-exist")));
    const log = logFrom([]);
    expect(compose(y, log, 100)).toBe(false);
  });

  it("alert_state: cycle detection returns false", () => {
    const x = rule("Xc", and(alertState("Yc")));
    const y = rule("Yc", and(alertState("Xc")));
    const log = logFrom([]);
    expect(compose(x, log, 100, { rules: [y] })).toBe(false);
    expect(compose(y, log, 100, { rules: [x] })).toBe(false);
  });

  it("alert_state with for_minutes requires sustained truth at boundary", () => {
    const xLeaf = leaf("threshold");
    const x = rule("Xf", and(xLeaf));
    const y = rule("Yf", and(alertState("Xf", "firing", 5)));
    // X has been firing for 10 min — both endpoints true
    const queryAt = 20 * 60_000;
    const log = logFrom([{ ruleId: "Xf", leafId: 0, points: [[0, true]] }]);
    expect(compose(y, log, queryAt, { rules: [x] })).toBe(true);

    // X only became true 2 min ago; for_minutes=5 → boundary at queryAt - 5min has X=false
    const recentLog = logFrom([
      {
        ruleId: "Xf",
        leafId: 0,
        points: [
          [0, false],
          [queryAt - 2 * 60_000, true],
        ],
      },
    ]);
    expect(compose(y, recentLog, queryAt, { rules: [x] })).toBe(false);
  });

  it("mixed tree: AND(threshold, NOT(trend), sustained(5min, iob))", () => {
    const t = leaf("threshold");
    const tr = leaf("trend");
    const i = leaf("iob");
    const r = rule("rmix", and(t, not(tr), sustained(5, i)));
    // id 0 = threshold, id 1 = trend (inside NOT), id 2 = iob (inside sustained)
    const queryAt = 30 * 60_000;
    const log = logFrom([
      { ruleId: "rmix", leafId: 0, points: [[0, true]] },
      { ruleId: "rmix", leafId: 1, points: [[0, false]] }, // NOT inverts → true
      { ruleId: "rmix", leafId: 2, points: [[0, true]] }, // sustained 30min
    ]);
    expect(compose(r, log, queryAt)).toBe(true);
  });

  it("leaf with no transition data resolves to false", () => {
    const a = leaf("threshold");
    const r = rule("rno", and(a));
    const log = logFrom([]);
    expect(compose(r, log, 100)).toBe(false);
  });

  it("works on a JSON-deserialised rule (no pre-existing uids on payload)", () => {
    // Simulates a rule freshly fetched from the API — conditionParams comes
    // straight from JSON, so neither it nor any nested children have _uid.
    const r: AlertRuleResponse = {
      id: "rJson",
      name: "rJson",
      conditionType: AlertConditionType.Composite,
      conditionParams: {
        operator: "and",
        conditions: [
          { type: "threshold", threshold: { operator: "<", value: 70 } },
          { type: "trend", trend: { bucket: "falling" } },
        ],
      },
    };
    const log = logFrom([
      { ruleId: "rJson", leafId: 0, points: [[0, true]] },
      { ruleId: "rJson", leafId: 1, points: [[0, true]] },
    ]);
    const tree = nodeFromApi(r.conditionType, r.conditionParams)!;
    const leafIdsByRule = new Map([[r.id!, assignLeafIds(tree)]]);
    const treeByRule = new Map([[r.id!, tree]]);
    const truths = new RuleTruths({
      rules: [r],
      treeByRule,
      leafIdsByRule,
      log,
      disabledRuleIds: new Set(),
    });
    expect(truths.at(tree, 100)).toBe(true);
  });

  it("sustained-of-composite: AND of two leaves true at boundary and at atMs", () => {
    const a = leaf("threshold");
    const b = leaf("trend");
    const r = rule("rsoc", and(sustained(5, and(a, b))));
    const queryAt = 30 * 60_000;
    // Both leaves are true from t=0 onwards — true at boundary (queryAt - 5min) and at queryAt.
    const log = logFrom([
      { ruleId: "rsoc", leafId: 0, points: [[0, true]] },
      { ruleId: "rsoc", leafId: 1, points: [[0, true]] },
    ]);
    expect(compose(r, log, queryAt)).toBe(true);
  });

  it("sustained-of-composite: false until the group has been true for the time", () => {
    const r = rule("rsoc2", and(sustained(5, and(leaf("threshold"), leaf("trend")))));
    const minute = 60_000;
    const log = logFrom([
      { ruleId: "rsoc2", leafId: 0, points: [[0, true]] },
      {
        ruleId: "rsoc2",
        leafId: 1,
        points: [
          [0, false],
          [20 * minute, true],
        ],
      },
    ]);
    expect(compose(r, log, 23 * minute)).toBe(false);
    expect(compose(r, log, 25 * minute)).toBe(true);
  });

  it("alert_state delivered reads the replay's own answer, not whether the other rule is true", () => {
    const x = rule("Xd", and(leaf("threshold")));
    const y = rule("Yd", and(alertState("Xd", "delivered")));
    const log = logFrom([
      { ruleId: "Xd", leafId: 0, points: [[0, true]] },
      {
        ruleId: "Yd",
        leafId: 0,
        points: [
          [0, false],
          [200, true],
        ],
      },
    ]);
    expect(compose(y, log, 100, { rules: [x] })).toBe(false);
    expect(compose(y, log, 200, { rules: [x] })).toBe(true);
    expect(compose(y, log, 200, { rules: [x], disabled: new Set(["Xd"]) })).toBe(false);
  });

  it("alert_state delivered is not known without the replay's answer", () => {
    const x = rule("Xn", and(leaf("threshold")));
    const log = logFrom([{ ruleId: "Xn", leafId: 0, points: [[0, true]] }]);
    const delivered = rule("Yn", and(alertState("Xn", "delivered")));
    expect(compose(delivered, log, 100, { rules: [x] })).toBe(false);
    const firing = rule("Yn", and(alertState("Xn", "firing")));
    expect(compose(firing, log, 100, { rules: [x] })).toBe(true);
  });

  it("alert_state: a replayed alert is never acknowledged, so it stays unacknowledged", () => {
    const xLeaf = leaf("threshold");
    const x = rule("Xa", and(xLeaf));
    const log = logFrom([{ ruleId: "Xa", leafId: 0, points: [[0, true]] }]);
    const acknowledged = rule("Ya", and(alertState("Xa", "acknowledged")));
    expect(compose(acknowledged, log, 100, { rules: [x] })).toBe(false);
    const unacknowledged = rule("Yu", and(alertState("Xa", "unacknowledged")));
    expect(compose(unacknowledged, log, 100, { rules: [x] })).toBe(true);
  });

  const minute = 60_000;

  describe("for at least", () => {
    it("starts again after a stretch in which no part of a group was true", () => {
      const x = rule("X", and(leaf()));
      const r = rule("R", and(sustained(15, or(alertState("X"), leaf("iob")))));
      const log = logFrom([
        {
          ruleId: "X",
          leafId: 0,
          points: [
            [0, true],
            [25 * minute, false],
          ],
        },
        { ruleId: "R", leafId: 1, points: [[0, false]] },
      ]);
      expect(compose(r, log, 14 * minute, { rules: [x] })).toBe(false);
      expect(compose(r, log, 24 * minute, { rules: [x] })).toBe(true);
      expect(compose(r, log, 30 * minute, { rules: [x] })).toBe(false);
    });

    describe("in a gap between readings", () => {
      const lowUntil40 = {
        ruleId: "R",
        leafId: 0,
        points: [
          [0, true],
          [40 * minute, false],
        ] as Array<[number, boolean]>,
      };

      it("stays false when the condition ended by the next evaluation", () => {
        const log = logFrom([lowUntil40], { R: [0, 5 * minute, 40 * minute] });
        const r = rule("R", and(sustained(15, leaf())));
        for (const at of [15, 30, 39, 40]) expect(compose(r, log, at * minute)).toBe(false);
      });

      it("is true from the first evaluation after its time, not from the end of it", () => {
        const log = logFrom([lowUntil40], { R: [0, 5 * minute, 22 * minute, 40 * minute] });
        const r = rule("R", and(sustained(15, leaf())));
        expect(compose(r, log, 22 * minute - 1)).toBe(false);
        expect(compose(r, log, 22 * minute)).toBe(true);
        expect(compose(r, log, 40 * minute)).toBe(false);
      });

      it("reads the evaluations of the rule it is in, not of the alert it reads", () => {
        const x = rule("X", and(leaf()));
        const off = rule("Z", and(leaf()));
        const r = rule("R", and(or(alertState("X", "firing", 15), alertState("Z"))));
        const log = logFrom([{ ruleId: "X", leafId: 0, points: [[0, true]] }], {
          X: [0, 5 * minute, 15 * minute, 30 * minute],
          R: [0, 30 * minute],
        });
        const only = { rules: [x, off], disabled: new Set(["Z"]) };
        expect(compose(r, log, 29 * minute, only)).toBe(false);
        expect(compose(r, log, 30 * minute, only)).toBe(true);
      });
    });

    it("waits for an evaluation of its own rule when another part of the alert it reads changes", () => {
      // X reads an alert that is switched off, so its state is worked out here.
      const x = rule("X", and(or(leaf(), leaf()), not(alertState("Z"))));
      const off = rule("Z", and(leaf()));
      const r = rule("R", and(alertState("X", "firing", 15)));
      const log = logFrom(
        [
          { ruleId: "X", leafId: 0, points: [[0, true]] },
          {
            ruleId: "X",
            leafId: 1,
            points: [
              [0, false],
              [20 * minute, true],
              [40 * minute, false],
            ],
          },
        ],
        { X: [0, 20 * minute, 40 * minute], R: [0, 30 * minute] }
      );
      const only = { rules: [x, off], disabled: new Set(["Z"]) };
      expect(compose(r, log, 29 * minute, only)).toBe(false);
      expect(compose(r, log, 30 * minute, only)).toBe(true);
      expect(compose(r, log, 41 * minute, only)).toBe(true);
    });

    it("carries on while one part of a group takes over from the other", () => {
      const r = rule("R", and(sustained(15, or(leaf(), leaf("iob")))));
      const log = logFrom([
        {
          ruleId: "R",
          leafId: 0,
          points: [
            [0, true],
            [10 * minute, false],
          ],
        },
        {
          ruleId: "R",
          leafId: 1,
          points: [
            [0, false],
            [8 * minute, true],
          ],
        },
      ]);
      expect(compose(r, log, 15 * minute - 1)).toBe(false);
      expect(compose(r, log, 15 * minute)).toBe(true);
    });

    it("is not true of the opposite of an alert that is firing now", () => {
      const x = rule("X", and(leaf()));
      const r = rule("R", and(sustained(15, not(alertState("X")))));
      const log = logFrom([
        {
          ruleId: "X",
          leafId: 0,
          points: [
            [0, false],
            [25 * minute, true],
          ],
        },
      ]);
      expect(compose(r, log, 24 * minute, { rules: [x] })).toBe(true);
      expect(compose(r, log, 30 * minute, { rules: [x] })).toBe(false);
    });

    it("counts from the start of the log, not from before it", () => {
      const r = rule("R", and(sustained(10, not(leaf()))));
      const log = logFrom([{ ruleId: "R", leafId: 0, points: [[0, false]] }]);
      expect(compose(r, log, 5 * minute)).toBe(false);
      expect(compose(r, log, 10 * minute)).toBe(true);
    });

    it("counts the time with no other alert from the start of the log too", () => {
      const r = rule("R", and(sustained(10, not(alertState("X"))), leaf()));
      const log = logFrom([{ ruleId: "R", leafId: 1, points: [[0, true]] }]);
      expect(compose(r, log, 5 * minute)).toBe(false);
      expect(compose(r, log, 10 * minute)).toBe(true);
    });

    it("keeps its time over a stretch that is not known, and is not true in it", () => {
      const r = rule("R", and(sustained(10, leaf())));
      const log = logFrom([
        {
          ruleId: "R",
          leafId: 0,
          points: [
            [0, false],
            [2 * minute, true],
            [5 * minute, undefined],
            [13 * minute, true],
          ],
        },
      ]);
      expect(compose(r, log, 12 * minute)).toBe(false);
      expect(compose(r, log, 13 * minute)).toBe(true);

      const twice = rule("R", and(sustained(3, sustained(3, leaf()))));
      const gap = logFrom([
        {
          ruleId: "R",
          leafId: 0,
          points: [
            [0, true],
            [5 * minute, undefined],
            [7 * minute, true],
          ],
        },
      ]);
      expect(compose(twice, gap, 7 * minute)).toBe(true);
    });
  });

  describe("a fact that is not known", () => {
    const unknownIob = logFrom([
      { ruleId: "R", leafId: 0, points: [[0, undefined]] },
      { ruleId: "R", leafId: 1, points: [[0, true]] },
      { ruleId: "R", leafId: 2, points: [[0, false]] },
    ]);

    it.each([
      [
        "NOT",
        (u: ConditionNode, t: ConditionNode, f: ConditionNode) => and(not(u), or(t, f)),
        false,
      ],
      [
        "true AND unknown",
        (u: ConditionNode, t: ConditionNode, f: ConditionNode) => and(and(u, t), not(f)),
        false,
      ],
      [
        "NOT (true AND unknown)",
        (u: ConditionNode, t: ConditionNode, f: ConditionNode) => and(not(and(u, t)), not(f)),
        false,
      ],
      [
        "true OR unknown",
        (u: ConditionNode, t: ConditionNode, f: ConditionNode) => and(or(u, t), not(f)),
        true,
      ],
    ])("%s", (_, tree, expected) => {
      const r = rule("R", tree(leaf("iob"), leaf(), leaf()));
      expect(compose(r, unknownIob, minute)).toBe(expected);
    });

    it("NOT (false AND unknown) is true", () => {
      const log = logFrom([
        { ruleId: "R", leafId: 0, points: [[0, undefined]] },
        { ruleId: "R", leafId: 1, points: [[0, false]] },
      ]);
      expect(compose(rule("R", and(not(and(leaf("iob"), leaf())))), log, minute)).toBe(true);
    });

    it("NOT of a leaf the replay did not evaluate is not true", () => {
      expect(compose(rule("R", and(not(leaf()))), logFrom([]), minute)).toBe(false);
    });

    it("leaves another alert open or closed, unless its rule says what missing data means", () => {
      const log = logFrom([
        {
          ruleId: "X",
          leafId: 0,
          points: [
            [0, true],
            [5 * minute, undefined],
          ],
        },
      ]);
      const r = rule("R", and(alertState("X")));
      const x = rule("X", and(leaf()));
      expect(compose(r, log, 6 * minute, { rules: [x] })).toBe(true);
      expect(compose(r, log, 6 * minute, { rules: [{ ...x, onUnknown: "not_met" }] })).toBe(false);
      const shut = logFrom([{ ruleId: "X", leafId: 0, points: [[0, undefined]] }]);
      expect(compose(r, shut, minute, { rules: [x] })).toBe(false);
      expect(compose(r, shut, minute, { rules: [{ ...x, onUnknown: "met" }] })).toBe(true);
    });
  });

  describe("another alert", () => {
    /** X's condition ends at 5, but the replay kept X open until 12, as its hysteresis does. */
    const log = logFrom([
      {
        ruleId: "X",
        leafId: 0,
        points: [
          [0, true],
          [5 * minute, false],
        ],
      },
      {
        ruleId: "R",
        leafId: 0,
        points: [
          [0, true],
          [12 * minute, false],
        ],
      },
    ]);

    it("is open for as long as the replay says", () => {
      const x = rule("X", and(leaf()));
      const r = rule("R", and(alertState("X")));
      expect(compose(r, log, 10 * minute, { rules: [x] })).toBe(true);
    });

    it("is worked out again when it, or a rule it reads, is switched off", () => {
      const r = rule("R", and(alertState("X")));
      const x = rule("X", and(leaf()));
      expect(compose(r, log, minute, { rules: [x], disabled: new Set(["X"]) })).toBe(false);

      const reader = rule("X", and(leaf(), alertState("Z")));
      const z = rule("Z", and(leaf()));
      expect(compose(r, log, minute, { rules: [reader, z], disabled: new Set(["Z"]) })).toBe(false);
      expect(compose(r, log, minute, { rules: [reader, z] })).toBe(true);
    });
  });

  it("leaves out a group the editor has left empty, as the replay does", () => {
    const r = rule("R", and(leaf(), or(), not(and())));
    const log = logFrom([{ ruleId: "R", leafId: 0, points: [[0, true]] }]);
    expect(compose(r, log, minute)).toBe(true);
  });
});
