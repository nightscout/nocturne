import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect } from "vitest";
import RuleSidebar from "./RuleSidebar.svelte";
import { TruthLog, assignNodeIds } from "./replayTruth";
import {
  AlertConditionType,
  AlertRuleSeverity,
  type AlertRuleResponse,
} from "@nocturne/api-client";
import type { ConditionNode } from "./types";

function leaf(uid: string): ConditionNode {
  return { type: "threshold", _uid: uid, threshold: { operator: "<", value: 70 } };
}

function and(uid: string, ...children: ConditionNode[]): ConditionNode {
  return {
    type: "composite",
    _uid: uid,
    composite: { operator: "and", conditions: children },
  };
}

function makeRule(id: string, name: string, _condition: ConditionNode): AlertRuleResponse {
  return {
    id,
    name,
    severity: AlertRuleSeverity.Warning,
    isEnabled: true,
    sortOrder: 0,
    conditionType: AlertConditionType.Composite,
    conditionParams: undefined,
    channels: [],
  };
}

describe("RuleSidebar", () => {
  const not = (uid: string, child: ConditionNode): ConditionNode => ({
    type: "not",
    _uid: uid,
    not: { child },
  });
  const lasting = (uid: string, minutes: number, child: ConditionNode): ConditionNode => ({
    type: "sustained",
    _uid: uid,
    sustained: { minutes, child },
  });

  const shown = (id: string) =>
    Array.from(document.querySelectorAll(`[data-testid="${id}"]`), (el) =>
      el.getAttribute("data-truth")
    );

  /** Renders one rule whose conditions have the given truths, in the order of their node ids. */
  async function renderTree(tree: ConditionNode, truths: boolean[], disabled = false) {
    await render(RuleSidebar, {
      rules: [makeRule("R1", "Rule One", tree)],
      editingRuleId: "R1",
      treeByRule: new Map([["R1", tree]]),
      nodeIdsByRule: new Map([["R1", assignNodeIds(tree)]]),
      truthLog: new TruthLog({
        R1: truths.map((value, nodeId) => ({
          nodeId,
          points: [
            { atMs: 0, value: !value },
            { atMs: 50, value },
            { atMs: 200, value: !value },
          ],
        })),
      }),
      currentTimeMs: 100,
      disabledRuleIds: new Set<string>(disabled ? ["R1"] : []),
      availableRules: [],
    });
    return {
      dot: shown("rule-status-pip"),
      rows: shown("rule-leaf"),
      group: shown("rule-group"),
    };
  }

  // Each truth is one no evaluation in the browser would reach from the others.
  it.each([
    { name: "the dot", truths: [true, false, false], dot: "true", rows: ["false", "false"] },
    { name: "a row", truths: [false, false, true], dot: "false", rows: ["false", "true"] },
  ])("shows on $name what the replay says of it", async ({ truths, dot, rows }) => {
    const tree = and("g", leaf("a"), leaf("b"));
    expect(await renderTree(tree, truths)).toEqual({ dot: [dot], rows, group: [] });
  });

  it.each<[string, ConditionNode]>([
    ["for at least", lasting("s", 15, leaf("a"))],
    ["NOT", not("n", leaf("a"))],
    ["NOT and for at least", not("n", lasting("s", 15, leaf("a")))],
  ])("shows a row with its %s, and the same on the dot of its rule", async (_, tree) => {
    const inner = [...assignNodeIds(tree)].slice(1).map(() => false);
    expect(await renderTree(tree, [true, ...inner])).toEqual({
      dot: ["true"],
      rows: ["true"],
      group: [],
    });
  });

  it.each<[string, (group: ConditionNode) => ConditionNode, string]>([
    ["NOT", (g) => not("n", g), "Not (Glucose below 70 mg/dL and Glucose below 70 mg/dL)"],
    [
      "for at least",
      (g) => lasting("s", 10, g),
      "(Glucose below 70 mg/dL and Glucose below 70 mg/dL) for 10 minutes",
    ],
  ])("lists a group in “%s” and its conditions", async (_, wrap, words) => {
    const tree = and("g", wrap(and("inner", leaf("a"), leaf("b"))), leaf("c"));
    const truths = [false, true, false, true, false, true];
    expect(await renderTree(tree, truths)).toEqual({
      dot: ["false"],
      rows: ["true", "false", "true"],
      group: ["true"],
    });
    expect(document.querySelector('[data-testid="rule-group"]')?.textContent).toContain(words);
    expect(document.body.textContent).not.toContain("No conditions.");
  });

  it("shows nothing of a rule that is switched off as true", async () => {
    const off = await renderTree(and("g", leaf("a")), [true, true], true);
    expect(off).toEqual({ dot: ["false"], rows: ["false"], group: [] });
    await expect.element(page.getByText("Off", { exact: true })).toBeVisible();
    await expect.element(page.getByRole("switch", { name: "Enable Rule One" })).toBeVisible();
  });

  it("sets the alert under edit apart from the saved ones", async () => {
    const editingTree = and("g", leaf("a"));
    const otherTree = and("h", leaf("b"));
    const rules = [
      makeRule("R1", "Saved one", otherTree),
      makeRule("R2", "Night low", editingTree),
    ];

    await render(RuleSidebar, {
      rules,
      editingRuleId: "R2",
      treeByRule: new Map([
        ["R1", otherTree],
        ["R2", editingTree],
      ]),
      nodeIdsByRule: new Map([
        ["R1", assignNodeIds(otherTree)],
        ["R2", assignNodeIds(editingTree)],
      ]),
      truthLog: new TruthLog({}),
      currentTimeMs: 100,
      disabledRuleIds: new Set<string>(),
      availableRules: [],
    });

    const editing = document.querySelectorAll('[data-testid="rule-sidebar-editing"]');
    expect(editing.length).toBe(1);
    expect(editing[0].textContent).toContain("Night low");
    expect(editing[0].textContent).toContain("This alert");

    // Listed first, under its own heading, with the saved ones after theirs.
    const text = document.querySelector('[data-testid="rule-sidebar"]')?.textContent ?? "";
    expect(text.indexOf("This alert")).toBeLessThan(text.indexOf("Night low"));
    expect(text.indexOf("Night low")).toBeLessThan(text.indexOf("Other alerts"));
    expect(text.indexOf("Other alerts")).toBeLessThan(text.indexOf("Saved one"));
  });

  it("names no alert as under edit when none is", async () => {
    const tree = and("g", leaf("a"));

    await render(RuleSidebar, {
      rules: [makeRule("R1", "Saved one", tree)],
      treeByRule: new Map([["R1", tree]]),
      nodeIdsByRule: new Map([["R1", assignNodeIds(tree)]]),
      truthLog: new TruthLog({}),
      currentTimeMs: 100,
      disabledRuleIds: new Set<string>(),
      availableRules: [],
    });

    const text = document.querySelector('[data-testid="rule-sidebar"]')?.textContent ?? "";
    expect(text).not.toContain("This alert");
    expect(text).not.toContain("Other alerts");
  });
});
