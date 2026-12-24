import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("#lib/api/predictions.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getPredictionStatus: () => remoteQuery(() => ({ available: true })) };
});

const api = vi.hoisted(() => ({
  overlaps: (_autoResolve: string): boolean | Promise<boolean> => false,
  asked: [] as unknown[],
  suggestion: null as unknown,
}));

vi.mock("#lib/api/generated/alertRules.generated.remote.js", async () => {
  const { remoteCommand } = await import("#lib/test-stubs/remote-resource.js");
  return {
    suggestAutoResolve: remoteCommand(async () => ({ condition: await api.suggestion })),
    checkAutoResolveOverlap: remoteCommand(async (request) => {
      api.asked.push(request);
      const { autoResolve } = request as { autoResolve: unknown };
      return { overlaps: await api.overlaps(JSON.stringify(autoResolve)) };
    }),
    classifyForecastUse: remoteCommand(() => ({ forecastUse: "none" })),
  };
});

import AutoResolveSection from "./AutoResolveSection.svelte";
import type { ConditionNode } from "./types";

const show = (canEdit: boolean) =>
  render(AutoResolveSection, {
    enabled: true,
    condition: null,
    firingCondition: null,
    canEdit,
  });

const add = () => page.getByText("Add a condition that signals when the alert resolves.");
const missing = () => page.getByText("Auto-resolve is on, but it has no condition.");

describe("AutoResolveSection with no condition", () => {
  it("asks a reader who can change the rule for one", async () => {
    await show(true);

    await expect.element(add()).toBeVisible();
    expect(missing().elements()).toHaveLength(0);
  });

  it("tells a reader who cannot change the rule only that there is none", async () => {
    await show(false);

    await expect.element(missing()).toBeVisible();
    expect(add().elements()).toHaveLength(0);
  });
});

const limit = (operator: string, value: number): ConditionNode => ({
  type: "threshold",
  threshold: { operator, value },
});
const group = (child: ConditionNode): ConditionNode => ({
  type: "composite",
  composite: { operator: "and", conditions: [child] },
});

describe("AutoResolveSection suggestion", () => {
  const suggest = () => page.getByRole("button", { name: "Suggest" });
  const on = () => page.getByRole("switch", { name: /Close the alert automatically/ });
  const value = () => page.getByRole("spinbutton", { name: "Value" });

  afterEach(() => {
    vi.restoreAllMocks();
    api.suggestion = null;
  });

  it("switches closing on and shows the suggested condition", async () => {
    api.suggestion = limit(">", 85);
    await render(AutoResolveSection, {
      enabled: false,
      condition: null,
      firingCondition: group(limit("<", 85)),
      canEdit: true,
    });

    await suggest().click();

    await expect.element(on()).toBeChecked();
    await expect.element(value()).toHaveValue(85);
  });

  it("keeps the closing conditions the person does not want to replace", async () => {
    api.suggestion = limit(">", 85);
    await render(AutoResolveSection, {
      enabled: true,
      condition: group(limit(">", 100)),
      firingCondition: group(limit("<", 85)),
      canEdit: true,
    });

    await suggest().click();
    const question = page.getByRole("alertdialog", {
      name: "Replace the conditions with the suggestion?",
    });
    await question.getByRole("button", { name: "Cancel" }).click();

    await expect.element(question).not.toBeInTheDocument();
    await expect.element(value()).toHaveValue(100);
  });

  it("drops a suggestion for conditions that changed while it was on its way", async () => {
    let answer: (opposite: ConditionNode) => void = () => {};
    api.suggestion = new Promise((resolve) => (answer = resolve));
    const { rerender } = await render(AutoResolveSection, {
      enabled: false,
      condition: null,
      firingCondition: group(limit("<", 85)),
      canEdit: true,
    });
    await suggest().click();
    await expect.element(suggest()).toBeDisabled();

    await rerender({ firingCondition: group(limit("<", 60)) });
    answer(limit(">", 85));

    await expect.element(suggest()).toBeEnabled();
    await expect.element(on()).not.toBeChecked();
    expect(value().elements()).toHaveLength(0);
  });
});

describe("AutoResolveSection with a closing condition that overlaps", () => {
  const warning = () => page.getByTestId("auto-resolve-overlap");

  const showPair = (canEdit = true) =>
    render(AutoResolveSection, {
      enabled: true,
      condition: group(limit(">", 70)),
      firingCondition: group(limit("<", 85)),
      canEdit,
    });

  beforeEach(() => {
    api.asked = [];
    api.overlaps = (autoResolve) => autoResolve.includes("70");
    api.suggestion = limit(">", 85);
  });
  afterEach(() => {
    vi.restoreAllMocks();
    api.overlaps = () => false;
    api.suggestion = null;
  });

  it("warns, and takes the suggestion the API gives", async () => {
    await showPair();

    await expect.element(warning()).toBeVisible();
    expect(api.asked).toEqual([
      { condition: group(limit("<", 85)), autoResolve: group(limit(">", 70)) },
    ]);

    await page.getByRole("button", { name: "Use the suggested condition" }).click();
    await page.getByRole("alertdialog").getByRole("button", { name: "Replace" }).click();
    await expect.element(warning()).not.toBeInTheDocument();
    await expect.poll(() => api.asked.length).toBe(2);
    expect(JSON.stringify(api.asked[1])).toContain(JSON.stringify(limit(">", 85)));
    expect(warning().elements()).toHaveLength(0);
  });

  it("keeps the conditions when the person does not replace them", async () => {
    await showPair();

    await page.getByRole("button", { name: "Use the suggested condition" }).click();
    await page.getByRole("alertdialog").getByRole("button", { name: "Cancel" }).click();

    await expect.element(page.getByRole("alertdialog")).not.toBeInTheDocument();
    await expect.element(warning()).toBeVisible();
    expect(api.asked).toHaveLength(1);
  });

  it("says nothing when the API finds no overlap", async () => {
    api.overlaps = () => false;
    await showPair();

    await expect.poll(() => api.asked.length).toBe(1);
    expect(warning().elements()).toHaveLength(0);
  });

  it("keeps the warning of the current conditions when the answer for older ones comes late", async () => {
    const answers: ((overlaps: boolean) => void)[] = [];
    api.overlaps = () => new Promise((resolve) => answers.push(resolve));
    const { rerender } = await showPair();
    await expect.poll(() => answers).toHaveLength(1);
    await rerender({ firingCondition: group(limit("<", 90)) });
    await expect.poll(() => answers, { timeout: 5000 }).toHaveLength(2);
    answers[1](true);
    await expect.element(warning()).toBeVisible();

    answers[0](false);
    await new Promise((settled) => setTimeout(settled));

    await expect.element(warning()).toBeVisible();
  });

  it("does not ask for a reader who cannot change the rule", async () => {
    await showPair(false);

    await new Promise((settled) => setTimeout(settled, 600));
    expect(api.asked).toHaveLength(0);
    expect(warning().elements()).toHaveLength(0);
  });
});
