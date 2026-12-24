import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, beforeEach } from "vitest";
import RuleSidebar from "./RuleSidebar.svelte";

beforeEach(() => {
  try {
    sessionStorage.clear();
  } catch {
    // ignore
  }
});
import { LeafTransitionLog, assignLeafIds } from "./leafEval";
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
  it("renders a row per rule and shows leaf pips colored by transition state", async () => {
    const tree = and("g", leaf("a"), leaf("b"));
    const rule = makeRule("R1", "Rule One", tree);
    const ids = assignLeafIds(tree); // a→0, b→1
    const T = 1_000_000;
    const log = new LeafTransitionLog({
      R1: [
        {
          leafId: 0,
          points: [
            { atMs: 0, value: false },
            { atMs: 500, value: true },
          ],
        },
        { leafId: 1, points: [{ atMs: 0, value: false }] },
      ],
    });

    await render(RuleSidebar, {
      rules: [rule],
      editingRuleId: "R1",
      treeByRule: new Map([["R1", tree]]),
      leafIdsByRule: new Map([["R1", ids]]),
      leafLog: log,
      currentTimeMs: T,
      disabledRuleIds: new Set<string>(),
      availableRules: [{ id: "R1", name: "Rule One" }],
    });

    const leaves = document.querySelectorAll('[data-testid="rule-leaf"]');
    expect(leaves.length).toBe(2);
    // Editing rule expands by default, so both leaves are in the DOM.
    const byId: Record<string, Element> = {};
    for (const el of Array.from(leaves)) {
      byId[el.getAttribute("data-leaf-id") ?? ""] = el;
    }
    expect(byId["0"]?.getAttribute("data-truth")).toBe("true");
    expect(byId["1"]?.getAttribute("data-truth")).toBe("false");
  });

  it("rule status pip reflects composed truth (false when a leaf is false in AND)", async () => {
    const tree = and("g", leaf("a"), leaf("b"));
    const rule = makeRule("R1", "Rule One", tree);
    const ids = assignLeafIds(tree);
    const log = new LeafTransitionLog({
      R1: [
        { leafId: 0, points: [{ atMs: 0, value: true }] },
        { leafId: 1, points: [{ atMs: 0, value: false }] },
      ],
    });
    await render(RuleSidebar, {
      rules: [rule],
      editingRuleId: "R1",
      treeByRule: new Map([["R1", tree]]),
      leafIdsByRule: new Map([["R1", ids]]),
      leafLog: log,
      currentTimeMs: 100,
      disabledRuleIds: new Set<string>(),
      availableRules: [],
    });
    const pip = document.querySelector('[data-testid="rule-status-pip"]');
    expect(pip?.getAttribute("data-truth")).toBe("false");
  });

  it("rule status pip is true when both leaves of an AND are true", async () => {
    const tree = and("g", leaf("a"), leaf("b"));
    const rule = makeRule("R1", "Rule One", tree);
    const ids = assignLeafIds(tree);
    const log = new LeafTransitionLog({
      R1: [
        { leafId: 0, points: [{ atMs: 0, value: true }] },
        { leafId: 1, points: [{ atMs: 0, value: true }] },
      ],
    });
    await render(RuleSidebar, {
      rules: [rule],
      editingRuleId: "R1",
      treeByRule: new Map([["R1", tree]]),
      leafIdsByRule: new Map([["R1", ids]]),
      leafLog: log,
      currentTimeMs: 100,
      disabledRuleIds: new Set<string>(),
      availableRules: [],
    });
    const pip = document.querySelector('[data-testid="rule-status-pip"]');
    expect(pip?.getAttribute("data-truth")).toBe("true");
  });

  it("disabled rules compose to false even when leaves are true", async () => {
    const tree = and("g", leaf("a"));
    const rule = makeRule("R1", "Rule One", tree);
    const ids = assignLeafIds(tree);
    const log = new LeafTransitionLog({
      R1: [{ leafId: 0, points: [{ atMs: 0, value: true }] }],
    });
    await render(RuleSidebar, {
      rules: [rule],
      editingRuleId: "R1",
      treeByRule: new Map([["R1", tree]]),
      leafIdsByRule: new Map([["R1", ids]]),
      leafLog: log,
      currentTimeMs: 100,
      disabledRuleIds: new Set<string>(["R1"]),
      availableRules: [],
    });
    const pip = document.querySelector('[data-testid="rule-status-pip"]');
    expect(pip?.getAttribute("data-truth")).toBe("false");
  });

  it.each([
    [true, "Not true:", "false"],
    [false, "True:", "true"],
  ])("says of a NOT condition, while its inner one is %s: %s", async (inner, says, truth) => {
    const tree = and("g", { type: "not", _uid: "n", not: { child: leaf("a") } });

    await render(RuleSidebar, {
      rules: [makeRule("R1", "Rule One", tree)],
      editingRuleId: "R1",
      treeByRule: new Map([["R1", tree]]),
      leafIdsByRule: new Map([["R1", assignLeafIds(tree)]]),
      leafLog: new LeafTransitionLog({
        R1: [{ leafId: 0, points: [{ atMs: 0, value: inner }] }],
      }),
      currentTimeMs: 100,
      disabledRuleIds: new Set<string>(),
      availableRules: [],
    });

    await expect.element(page.getByTestId("rule-leaf")).toMatchTextContent(says);
    await expect.element(page.getByTestId("rule-status-pip")).toHaveAttribute("data-truth", truth);
  });

  it("leaves a rule out once it is switched off, and takes it back", async () => {
    const tree = and("g", leaf("a"));
    await render(RuleSidebar, {
      rules: [makeRule("R1", "Rule One", tree)],
      editingRuleId: "R1",
      treeByRule: new Map([["R1", tree]]),
      leafIdsByRule: new Map([["R1", assignLeafIds(tree)]]),
      leafLog: new LeafTransitionLog({
        R1: [{ leafId: 0, points: [{ atMs: 0, value: true }] }],
      }),
      currentTimeMs: 100,
      disabledRuleIds: new Set<string>(),
      availableRules: [],
    });
    const pip = page.getByTestId("rule-status-pip");
    await expect.element(pip).toHaveAttribute("data-truth", "true");

    await page.getByRole("switch", { name: "Disable Rule One" }).click();
    await expect.element(page.getByText("Off", { exact: true })).toBeVisible();
    await expect.element(pip).toHaveAttribute("data-truth", "false");

    await page.getByRole("switch", { name: "Enable Rule One" }).click();
    await expect.element(pip).toHaveAttribute("data-truth", "true");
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
      leafIdsByRule: new Map([
        ["R1", assignLeafIds(otherTree)],
        ["R2", assignLeafIds(editingTree)],
      ]),
      leafLog: new LeafTransitionLog({}),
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
      leafIdsByRule: new Map([["R1", assignLeafIds(tree)]]),
      leafLog: new LeafTransitionLog({}),
      currentTimeMs: 100,
      disabledRuleIds: new Set<string>(),
      availableRules: [],
    });

    const text = document.querySelector('[data-testid="rule-sidebar"]')?.textContent ?? "";
    expect(text).not.toContain("This alert");
    expect(text).not.toContain("Other alerts");
  });
});
