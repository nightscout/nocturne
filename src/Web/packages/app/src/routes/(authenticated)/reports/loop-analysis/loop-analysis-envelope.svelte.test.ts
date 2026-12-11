import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { Component } from "svelte";
import { page as pageState } from "$app/state";
import { resetWatercolour } from "#lib/test-stubs/watercolour-deferral.svelte.js";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import {
  ALL_SCOPES,
  profileResponse,
} from "#lib/components/reports/loop-analysis/daily-profile.test-fixtures.js";
import { loopHealthResponse } from "#lib/components/reports/loop-analysis/loop-health.test-fixtures.js";
import Harness from "./LoopAnalysisHarness.test.svelte";

vi.mock("#lib/stores/realtime-store.svelte.js", async (importOriginal) =>
  (await import("#lib/test-stubs/tenant-thresholds.js")).withGlucoseCeiling(await importOriginal())
);

// The exercise picker reads its list only when opened; these tests never open it.
vi.mock("#lib/api/generated/exerciseAdjustments.generated.remote.js", () => ({
  getExerciseAdjustments: () => ({ current: undefined, error: undefined, loading: true }),
  saveExerciseAdjustments: async () => ({}),
}));

/** Every call of each remote function: with the real contextResource below, each is one request. */
const requests = vi.hoisted(() => ({ envelope: [] as unknown[], page: [] as unknown[] }));

vi.mock(
  "#lib/watercolour-deferral.svelte.js",
  () => import("#lib/test-stubs/watercolour-deferral.svelte.js")
);

vi.mock("$app/state", async () => {
  const stub = await vi.importActual<typeof import("$app/state")>("$app/state");
  const { reactiveFields } = await import("#lib/test-stubs/reactive-fields.svelte.js");
  return { ...stub, page: reactiveFields({ ...stub.page }) };
});

vi.mock("#lib/api/generated/loopAnalysis.generated.remote.js", () => ({
  getEnvelope: (input: unknown) => {
    requests.envelope.push(input);
    return remoteQuery(() => profileResponse());
  },
  getDailyProfile: (input: unknown) => {
    requests.page.push(input);
    return remoteQuery(() => profileResponse());
  },
  getLoopHealth: (input: unknown) => {
    requests.page.push(input);
    return remoteQuery(() => loopHealthResponse());
  },
}));

vi.mock("#lib/hooks/date-params.svelte.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("#lib/hooks/date-params.svelte.js")>()),
  requireDateParamsContext: () => ({ fromDay: "2026-10-09", toDay: "2026-10-22" }),
}));

describe("the Loop Analysis envelope", () => {
  afterEach(() => resetWatercolour());

  beforeEach(() => {
    requests.envelope.length = 0;
    requests.page.length = 0;
    for (const key of Object.keys(pageState.data)) delete pageState.data[key];
    Object.assign(pageState.data, { effectivePermissions: ALL_SCOPES, user: { id: "member" } });
  });

  it("is requested once for a move between pages, which requests only the new page", async () => {
    pageState.url = new URL(
      "http://localhost/reports/loop-analysis/daily-profile?days=14&weekdays=6"
    ) as typeof pageState.url;
    const daily: Component = (await import("./daily-profile/+page.svelte")).default;
    const health: Component = (await import("./loop-health/+page.svelte")).default;
    const screen = render(Harness, { report: daily });
    await expect.element(page.getByRole("slider", { name: "Glucose", exact: true })).toBeVisible();
    expect(requests.envelope).toHaveLength(1);
    const pagesBefore = requests.page.length;

    pageState.url = new URL(
      "http://localhost/reports/loop-analysis/loop-health?days=14&weekdays=6"
    ) as typeof pageState.url;
    await screen.rerender({ report: health });
    await expect.element(page.getByRole("slider", { name: "Closed loop by hour" })).toBeVisible();

    expect(requests.envelope).toHaveLength(1);
    expect(requests.page.length).toBe(pagesBefore + 1);
    expect(requests.page.at(-1)).toEqual(requests.envelope[0]);
  });
});
