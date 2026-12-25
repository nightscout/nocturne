import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, it, expect, vi } from "vitest";
import { page as pageState } from "$app/state";
import RuleBuilder from "./RuleBuilder.svelte";
import { defaultPayload, ensureCompositeRoot, type ConditionNode, type RulePurpose } from "./types";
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

  it("says NOT before a condition made the opposite", async () => {
    await renderLow("notify");
    await expect.element(actions()).toBeVisible();
    expect(page.getByText("NOT", { exact: true }).elements()).toHaveLength(0);

    await actions().click();
    await page.getByRole("menuitem", { name: "Make it the opposite (NOT)" }).click();

    await expect.element(page.getByText("NOT", { exact: true })).toBeVisible();
  });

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
