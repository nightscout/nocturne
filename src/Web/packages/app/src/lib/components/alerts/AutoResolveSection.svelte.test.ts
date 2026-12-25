import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("#lib/api/predictions.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getPredictionStatus: () => remoteQuery(() => ({ available: true })) };
});

const api = vi.hoisted(() => ({
  overlaps: (_autoResolve: string): boolean => false,
  asked: [] as unknown[],
  suggestion: null as unknown,
}));

vi.mock("#lib/api/generated/alertRules.generated.remote.js", async () => {
  const { remoteCommand } = await import("#lib/test-stubs/remote-resource.js");
  return {
    suggestAutoResolve: remoteCommand(() => ({ condition: api.suggestion })),
    checkAutoResolveOverlap: remoteCommand((request) => {
      api.asked.push(request);
      const { autoResolve } = request as { autoResolve: unknown };
      return { overlaps: api.overlaps(JSON.stringify(autoResolve)) };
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

describe("AutoResolveSection with a closing condition that overlaps", () => {
  const limit = (operator: string, value: number): ConditionNode => ({
    type: "threshold",
    threshold: { operator, value },
  });
  const group = (child: ConditionNode): ConditionNode => ({
    type: "composite",
    composite: { operator: "and", conditions: [child] },
  });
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

  it("does not ask for a reader who cannot change the rule", async () => {
    await showPair(false);

    await new Promise((settled) => setTimeout(settled, 600));
    expect(api.asked).toHaveLength(0);
    expect(warning().elements()).toHaveLength(0);
  });
});
