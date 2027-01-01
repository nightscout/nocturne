import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import { page as pageState } from "$app/state";
import { dragOver, sendDrag, startDrag } from "#lib/test-utils/drag.js";
import { markedBy } from "#lib/test-utils/forced-colors.js";
import RuleBuilder from "./RuleBuilder.svelte";
import {
  defaultPayload,
  ensureCompositeRoot,
  stripEditorFields,
  type ConditionNode,
  type RulePurpose,
} from "./types";
import { addLeaf } from "./ruleTree";

const forecast = vi.hoisted(() => ({
  missingSetting: null as string | null,
  use: "none" as string,
  asked: [] as unknown[],
}));

vi.mock("#lib/api/predictions.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getPredictionStatus: () =>
      remoteQuery(() => ({
        available: true,
        source: "OrefWasm",
        missingSetting: forecast.missingSetting,
      })),
  };
});

vi.mock("#lib/api/generated/profileActivations.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  const profileInUse = { name: "Default", source: "Entered" };
  return { getActivationStatus: () => remoteQuery(() => ({ profileInUse })) };
});

vi.mock("#lib/api/generated/alertRules.generated.remote.js", async () => {
  const { remoteCommand } = await import("#lib/test-stubs/remote-resource.js");
  return {
    classifyForecastUse: remoteCommand((request) => {
      forecast.asked.push(request);
      return { forecastUse: forecast.use };
    }),
  };
});

async function renderLow(purpose: RulePurpose) {
  const node = $state(ensureCompositeRoot(defaultPayload("threshold")));
  await render(RuleBuilder, { props: { node, purpose } });
  return node.composite!.conditions[0];
}

describe("RuleBuilder clear margin", () => {
  it("offers a clear margin in the conditions that start the alert, and removes it", async () => {
    const leaf = await renderLow("notify");

    await page.getByRole("button", { name: "Condition actions" }).click();
    await page.getByRole("menuitem", { name: "Add a clear margin" }).click();
    expect(leaf.threshold?.clear_margin).toBe(0);
    await expect.element(page.getByRole("spinbutton", { name: "Clear margin" })).toBeVisible();

    await page.getByRole("button", { name: "Condition actions" }).click();
    await page.getByRole("menuitem", { name: "Remove the clear margin" }).click();
    expect(leaf.threshold?.clear_margin).toBeUndefined();
    await expect
      .element(page.getByRole("spinbutton", { name: "Clear margin" }))
      .not.toBeInTheDocument();
  });

  it("removes the margin when “for at least” is added, and offers none inside it", async () => {
    const leaf = await renderLow("notify");
    leaf.threshold!.clear_margin = 5;

    await page.getByRole("button", { name: "Condition actions" }).click();
    await page.getByRole("menuitem", { name: "Add “for at least”" }).click();
    expect(leaf.threshold?.clear_margin).toBeUndefined();

    const actions = page.getByRole("button", { name: "Condition actions" });
    await expect.poll(() => actions.elements().length).toBe(1);
    await actions.click();
    await expect
      .element(page.getByRole("menuitem", { name: "Remove “for at least”" }))
      .toBeVisible();
    await expect
      .element(page.getByRole("menuitem", { name: "Add a clear margin" }))
      .not.toBeInTheDocument();
  });

  it("can remove a stored margin the input does not show, as on an exact-value comparison", async () => {
    const node = $state(
      ensureCompositeRoot({ type: "iob", iob: { operator: "==", value: 2, clear_margin: 1 } })
    );
    await render(RuleBuilder, { props: { node, purpose: "notify" } });
    const leaf = node.composite!.conditions[0];

    await expect
      .element(page.getByRole("spinbutton", { name: "Clear margin" }))
      .not.toBeInTheDocument();
    await page.getByRole("button", { name: "Condition actions" }).click();
    await page.getByRole("menuitem", { name: "Remove the clear margin" }).click();
    expect(leaf.iob?.clear_margin).toBeUndefined();
  });

  it("does not offer one in auto-resolve conditions, which read none", async () => {
    await renderLow("resolve");

    await page.getByRole("button", { name: "Condition actions" }).click();
    await expect
      .element(page.getByRole("menuitem", { name: "Make it the opposite (NOT)" }))
      .toBeVisible();
    await expect
      .element(page.getByRole("menuitem", { name: "Add a clear margin" }))
      .not.toBeInTheDocument();
  });
});

describe("RuleBuilder rows", () => {
  const actions = () => page.getByRole("button", { name: "Condition actions" });

  it("shows the minutes a condition under NOT waits, and offers no second “for at least”", async () => {
    const node = $state(
      ensureCompositeRoot({
        type: "not",
        not: {
          child: { type: "sustained", sustained: { minutes: 10, child: defaultPayload("iob") } },
        },
      })
    );
    await render(RuleBuilder, { props: { node, purpose: "notify" } });

    await expect.element(page.getByText("for at least")).toBeVisible();
    await expect.element(page.getByRole("spinbutton", { name: "Minutes" })).toHaveValue(10);

    await actions().click();
    await expect.element(page.getByRole("menuitem", { name: "Remove NOT" })).toBeVisible();
    expect(page.getByRole("menuitem", { name: "Add “for at least”" }).elements()).toHaveLength(0);
  });

  it.each([
    ["all of", "and"],
    ["any of", "or"],
  ])("puts a condition in an “%s” group", async (words, operator) => {
    const node = $state(ensureCompositeRoot(defaultPayload("threshold")));
    await render(RuleBuilder, { props: { node, purpose: "notify" } });

    await actions().click();
    await page.getByRole("menuitem", { name: `Put in an “${words}” group` }).click();

    await expect.element(page.getByTestId("alert-condition-group")).toBeVisible();
    expect(node.composite?.conditions).toMatchObject([
      { type: "composite", composite: { operator, conditions: [{ type: "threshold" }] } },
    ]);
  });

  it.each([
    ["falling_fast", "lucide-arrow-down"],
    ["falling", "lucide-arrow-down-right"],
    ["flat", "lucide-arrow-right"],
    ["rising", "lucide-arrow-up-right"],
    ["rising_fast", "lucide-arrow-up"],
  ])("draws a %s trend with its own arrow", async (bucket, arrow) => {
    const node = $state(ensureCompositeRoot({ type: "trend", trend: { bucket } }));
    await render(RuleBuilder, { props: { node, purpose: "notify" } });

    const row = page.getByTestId("alert-condition-row");
    await expect.element(row).toBeVisible();
    expect(row.element().querySelectorAll(`svg.${arrow}`)).toHaveLength(1);
  });
});

describe("RuleBuilder wrapped conditions", () => {
  const openMenu = async (name: string) => {
    const actions = page.getByRole("button", { name });
    await expect.poll(() => actions.elements().length).toBe(1);
    await actions.click();
  };
  const choose = async (menu: string, item: string) => {
    await openMenu(menu);
    await page.getByRole("menuitem", { name: item }).click();
    await expect.element(page.getByRole("menu")).not.toBeInTheDocument();
  };
  const NOT = "Make it the opposite (NOT)";
  const FOR = "Add “for at least”";
  const row = "Condition actions";
  const group = "Group actions";

  const build = async (condition: ConditionNode) => {
    const node = $state(ensureCompositeRoot(condition));
    await render(RuleBuilder, { props: { node, purpose: "notify" } });
    return node;
  };

  it.each([
    [[NOT, FOR], "Not (Glucose below 70 mg/dL) for 15 minutes"],
    [[FOR, NOT], "Not (Glucose below 70 mg/dL for 15 minutes)"],
  ])("shows and edits a condition after %j", async (steps, words) => {
    const leaf = defaultPayload("threshold");
    const node = await build(leaf);
    for (const step of steps) await choose(row, step);

    await expect.element(page.getByText("NOT", { exact: true })).toBeVisible();
    await expect.element(page.getByTestId("alert-row-in-words")).toMatchTextContent(words);
    await page.getByRole("spinbutton", { name: "Value" }).fill("65");
    await page.getByRole("spinbutton", { name: "Minutes" }).fill("10");

    const saved = JSON.stringify(stripEditorFields(node));
    expect(saved).toContain('"value":65');
    expect(saved).toContain('"minutes":10');
  });

  it("keeps the minutes when the field is emptied", async () => {
    const node = await build(defaultPayload("threshold"));
    await choose(row, FOR);
    const minutes = page.getByRole("spinbutton", { name: "Minutes" });

    await minutes.fill("");
    (minutes.element() as HTMLInputElement).blur();

    await expect.element(minutes).toHaveValue(15);
    expect(node.composite?.conditions[0].sustained?.minutes).toBe(15);
  });

  it("shows and edits the conditions of a group after NOT and “for at least”", async () => {
    const node = await build({
      type: "composite",
      composite: {
        operator: "or",
        conditions: [
          { type: "threshold", threshold: { operator: "<", value: 70, clear_margin: 5 } },
        ],
      },
    });
    // The root is the group itself, so put it in one.
    const inner = { ...node, _uid: "inner" };
    node.composite = { operator: "and", conditions: [inner] };

    await choose(group, NOT);
    await expect.element(page.getByText("NOT", { exact: true })).toBeVisible();
    await expect.element(page.getByRole("spinbutton", { name: "Value" })).toHaveValue(70);

    await choose(group, FOR);
    await expect.element(page.getByRole("spinbutton", { name: "Minutes" })).toHaveValue(15);
    await page.getByRole("spinbutton", { name: "Value" }).fill("65");

    expect(stripEditorFields(node.composite!.conditions[0])).toMatchObject({
      type: "sustained",
      sustained: {
        minutes: 15,
        child: {
          type: "not",
          not: {
            child: { composite: { operator: "or", conditions: [{ threshold: { value: 65 } }] } },
          },
        },
      },
    });
    // "For at least" refuses a margin on any condition in it, so it goes and is not offered again.
    expect(JSON.stringify(node)).not.toContain("clear_margin");
    await openMenu(row);
    await expect.element(page.getByRole("menuitem", { name: FOR })).toBeVisible();
    expect(page.getByRole("menuitem", { name: "Add a clear margin" }).elements()).toHaveLength(0);
    await page.getByRole("menuitem", { name: NOT }).click();

    await choose(group, "Remove “for at least”");
    await choose(group, "Remove NOT");
    await expect.element(page.getByRole("spinbutton", { name: "Value" })).toHaveValue(65);
    expect(node.composite!.conditions[0].type).toBe("composite");
  });

  it("takes a row dropped onto a group inside a NOT, and not that group itself", async () => {
    const node = await build({
      type: "not",
      not: {
        child: {
          type: "composite",
          _uid: "inner",
          composite: { operator: "or", conditions: [defaultPayload("threshold")] },
        },
      },
    });
    addLeaf(node, "iob");
    const group = page.getByTestId("alert-condition-group");
    const rows = page.getByTestId("alert-condition-row");
    await expect.poll(() => rows.elements().length).toBe(2);
    sendDrag(group.element(), "dragstart");
    // Not cancelled: the browser refuses the drop.
    expect(sendDrag(group.element(), "dragover")).toBe(true);
    sendDrag(group.element(), "dragend");

    sendDrag(rows.elements()[1], "dragstart");
    expect(sendDrag(group.element(), "dragover")).toBe(false);
    await expect.element(group).toHaveClass("ring-2");
    sendDrag(group.element(), "drop");

    await expect.poll(() => node.composite?.conditions.length).toBe(1);
    const inside = () => node.composite?.conditions.at(-1)?.not?.child.composite?.conditions;
    expect(inside()).toMatchObject([{ type: "threshold" }, { type: "iob" }]);

    // Out again: the row moves, not the group that it is in.
    await expect.poll(() => group.getByTestId("alert-condition-row").elements().length).toBe(2);
    sendDrag(rows.elements()[1], "dragstart");
    const above = () => group.element().parentElement!.querySelector('[role="presentation"]')!;
    sendDrag(above(), "drop");
    await expect.poll(() => node.composite?.conditions.map((c) => c.type)).toEqual(["iob", "not"]);
    expect(inside()).toMatchObject([{ type: "threshold" }]);
  });

  it("marks each place a dragged condition lands, with forced colors", async () => {
    const group = (conditions: ConditionNode[]): ConditionNode => ({
      ...defaultPayload("composite"),
      composite: { operator: "or", conditions },
    });
    await build({
      type: "composite",
      composite: {
        operator: "and",
        conditions: [
          defaultPayload("threshold"),
          group([defaultPayload("iob"), group([defaultPayload("cob")])]),
        ],
      },
    });
    const rows = page.getByTestId("alert-condition-row");
    await expect.poll(() => rows.elements().length).toBe(3);
    await startDrag(rows.elements()[0]);
    const [outer, inner] = page.getByTestId("alert-condition-group").elements();
    const original = [window.innerWidth, window.innerHeight] as const;
    await page.viewport(original[0], 1200);
    try {
      // Above the outer group and above the row in it; the last one is the end of the outer group.
      const places = [...outer.parentElement!.querySelectorAll('[role="presentation"]')];

      for (const line of [places[0], places[1]])
        expect(await markedBy(line, () => dragOver(line))).toBeGreaterThan(0.5);
      expect(await markedBy(places.at(-1)!, () => dragOver(places.at(-1)!))).toBeGreaterThan(1);
      expect(await markedBy(outer, () => dragOver(outer))).toBeGreaterThan(1);

      await dragOver(inner);
      await expect.element(inner).toHaveClass("drop-mark");
      await expect.element(outer).not.toHaveClass("drop-mark");
    } finally {
      await page.viewport(...original);
    }
  });

  it("adds a condition to a group inside a NOT", async () => {
    const node = await build({
      type: "not",
      not: {
        child: {
          type: "composite",
          composite: { operator: "or", conditions: [defaultPayload("threshold")] },
        },
      },
    });
    const inside = page.getByTestId("alert-condition-group");
    await expect.element(inside.getByTestId("alert-condition-row")).toBeVisible();
    addLeaf(node.composite!.conditions[0].not!.child, "iob");
    await expect.poll(() => inside.getByTestId("alert-condition-row").elements().length).toBe(2);
  });
});

describe("RuleBuilder with the forecast off", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["*"] };
  });
  afterEach(() => {
    pageState.data = {};
    forecast.missingSetting = null;
    forecast.use = "none";
    forecast.asked = [];
  });

  async function renderWith(
    kinds: ("predicted" | "trend")[],
    purpose: RulePurpose = "notify"
  ): Promise<void> {
    const node: ConditionNode = $state(ensureCompositeRoot(defaultPayload("threshold")));
    for (const kind of kinds) addLeaf(node, kind);
    await render(RuleBuilder, { props: { node, purpose } });
  }

  it("says a rule that needs the forecast does not fire, naming the missing setting and where to set it", async () => {
    forecast.missingSetting = "sensitivity";
    forecast.use = "required";
    await renderWith(["predicted"]);

    const warning = page.getByTestId("rule-forecast-off");
    await expect
      .element(warning)
      .toMatchTextContent("This rule does not fire while the forecast is off.");
    await expect
      .element(warning.getByTestId("forecast-off"))
      .toMatchTextContent("Forecast off: no insulin sensitivity set.");
    await expect
      .element(
        warning.getByRole("link", { name: "Set the insulin sensitivity in the therapy profile." })
      )
      .toHaveAttribute("href", expect.stringMatching(/\/settings\/profile\?name=Default$/));
    expect(JSON.stringify(forecast.asked.at(-1))).toContain('"predicted"');
  });

  it("says only the forecast conditions stop when the rule can fire on the others", async () => {
    forecast.missingSetting = "sensitivity";
    forecast.use = "partly";
    await renderWith(["predicted"]);

    await expect
      .element(page.getByTestId("rule-forecast-off"))
      .toMatchTextContent(
        "While the forecast is off, only the forecast conditions stop. The other conditions still work."
      );
  });

  it("says conditions that close an alert are not true when they need the forecast", async () => {
    forecast.missingSetting = "sensitivity";
    forecast.use = "required";
    await renderWith(["predicted"], "resolve");

    await expect
      .element(page.getByTestId("rule-forecast-off"))
      .toMatchTextContent("These conditions are not true while the forecast is off.");
  });

  it("does not warn over a rule the server says does not read the forecast", async () => {
    forecast.missingSetting = "sensitivity";
    await renderWith(["trend"]);

    await vi.waitFor(() => expect(forecast.asked).toHaveLength(1));
    expect(page.getByTestId("rule-forecast-off").elements()).toHaveLength(0);
  });

  it("asks once after a run of edits, not once per edit", async () => {
    forecast.missingSetting = "sensitivity";
    forecast.use = "required";
    const node: ConditionNode = $state(ensureCompositeRoot(defaultPayload("threshold")));
    addLeaf(node, "predicted");
    await render(RuleBuilder, { props: { node, purpose: "notify" } });
    await vi.waitFor(() => expect(forecast.asked).toHaveLength(1));

    for (let edit = 0; edit < 3; edit++) {
      addLeaf(node, "trend");
      await new Promise((resolve) => setTimeout(resolve, 50));
    }

    await vi.waitFor(() => expect(forecast.asked).toHaveLength(2));
    await new Promise((resolve) => setTimeout(resolve, 600));
    expect(forecast.asked).toHaveLength(2);
    expect(JSON.stringify(forecast.asked.at(-1)).match(/"type":"trend"/g)).toHaveLength(3);
  });

  it("does not ask or warn while the forecast runs", async () => {
    forecast.use = "required";
    await renderWith(["predicted"]);

    await expect.element(page.getByText("Notify when")).toBeVisible();
    expect(page.getByTestId("rule-forecast-off").elements()).toHaveLength(0);
    expect(forecast.asked).toHaveLength(0);
  });
});

describe("RuleBuilder with a condition on another alert", () => {
  const builder = (state: string, negated: boolean): ConditionNode => {
    const leaf: ConditionNode = { type: "alert_state", alert_state: { alert_id: "a", state } };
    return ensureCompositeRoot({
      type: "composite",
      composite: {
        operator: "and",
        conditions: [negated ? { type: "not", not: { child: leaf } } : leaf],
      },
    });
  };
  const warning = () => page.getByTestId("alert-waits-on-firing");

  it("selects Delivered when the condition is negated, and Firing when it no longer is", async () => {
    const node = $state(builder("firing", false));
    await render(RuleBuilder, { props: { node } });
    const state = page.getByRole("button", { name: "State" });
    await expect.element(state).toMatchTextContent("Firing");

    await page.getByTestId("alert-row-actions").click();
    await page.getByRole("menuitem", { name: "Make it the opposite (NOT)" }).click();
    await expect.element(state).toMatchTextContent("Delivered");

    await page.getByTestId("alert-row-actions").click();
    await page.getByRole("menuitem", { name: "Remove NOT" }).click();
    await expect.element(state).toMatchTextContent("Firing");
  });

  describe("in a group inside a NOT", () => {
    const grouped = (inner: ConditionNode) =>
      ensureCompositeRoot({
        type: "not",
        not: { child: { type: "composite", composite: { operator: "or", conditions: [inner] } } },
      });
    const alert = (state: string): ConditionNode => ({
      type: "alert_state",
      alert_state: { alert_id: "a", state },
    });

    it("warns about Firing, and not when the condition has a NOT of its own", async () => {
      const node = $state(grouped(alert("firing")));
      await render(RuleBuilder, { props: { node, alertsThroughDnd: true } });
      await expect.element(warning()).toBeVisible();

      await page.getByTestId("alert-row-actions").click();
      await page.getByRole("menuitem", { name: "Make it the opposite (NOT)" }).click();

      await expect.element(warning()).not.toBeInTheDocument();
      await expect
        .element(page.getByRole("button", { name: "State" }))
        .toMatchTextContent("Firing");
    });

    it("counts a NOT around each group", async () => {
      const inner = grouped(alert("firing")).composite!.conditions[0];
      const node = $state(grouped(inner));
      await render(RuleBuilder, { props: { node, alertsThroughDnd: true } });
      await expect.element(page.getByRole("button", { name: "State" })).toBeVisible();
      expect(warning().query()).toBeNull();
    });

    it("selects Delivered for a condition added there", async () => {
      const node = $state(grouped(defaultPayload("iob")));
      await render(RuleBuilder, { props: { node } });

      const add = page.getByTestId("alert-condition-group").getByTestId("alert-add-condition");
      await add.click();
      await page.getByRole("menuitem", { name: /Other rule state/ }).click();

      await expect
        .element(page.getByRole("button", { name: "State" }))
        .toMatchTextContent("Delivered");
    });

    it("selects Firing when the NOT of the group is removed", async () => {
      const node = $state(grouped(alert("delivered")));
      await render(RuleBuilder, { props: { node } });

      await page.getByRole("button", { name: "Group actions" }).click();
      await page.getByRole("menuitem", { name: "Remove NOT" }).click();

      await expect
        .element(page.getByRole("button", { name: "State" }))
        .toMatchTextContent("Firing");
    });
  });

  it("leaves the state alone in an auto-resolve condition", async () => {
    const node = $state(builder("firing", false));
    await render(RuleBuilder, { props: { node, purpose: "resolve" } });
    await page.getByTestId("alert-row-actions").click();
    await page.getByRole("menuitem", { name: "Make it the opposite (NOT)" }).click();
    await expect.element(page.getByRole("button", { name: "State" })).toMatchTextContent("Firing");
  });

  it.each([
    { state: "firing", negated: true, alertsThroughDnd: true, warns: true },
    { state: "delivered", negated: true, alertsThroughDnd: true, warns: false },
    { state: "firing", negated: false, alertsThroughDnd: true, warns: false },
    { state: "firing", negated: true, alertsThroughDnd: false, warns: false },
  ])(
    "warns only about a rule that waits on Firing during Do Not Disturb: $state, NOT $negated, through $alertsThroughDnd",
    async ({ state, negated, alertsThroughDnd, warns }) => {
      const node = $state(builder(state, negated));
      await render(RuleBuilder, { props: { node, alertsThroughDnd } });
      await expect.element(page.getByRole("button", { name: "State" })).toBeVisible();
      if (warns) await expect.element(warning()).toBeVisible();
      else expect(warning().query()).toBeNull();
    }
  );
});
