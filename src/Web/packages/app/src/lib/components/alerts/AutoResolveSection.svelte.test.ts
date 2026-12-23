import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";

vi.mock("#lib/api/predictions.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getPredictionStatus: () => remoteQuery(() => ({ available: true })) };
});

vi.mock("#lib/api/generated/alertRules.generated.remote.js", async () => {
  const { remoteCommand } = await import("#lib/test-stubs/remote-resource.js");
  return {
    suggestAutoResolve: remoteCommand(() => ({ condition: null })),
    classifyForecastUse: remoteCommand(() => ({ forecastUse: "none" })),
  };
});

import AutoResolveSection from "./AutoResolveSection.svelte";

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
