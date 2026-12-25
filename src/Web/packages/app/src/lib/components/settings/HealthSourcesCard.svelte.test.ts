import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { HealthSourceList } from "@nocturne/api-client";

const lists = vi.hoisted(() => ({
  steps: {} as HealthSourceList,
  heartRate: {} as HealthSourceList,
}));
const { patch, refresh, toastError } = vi.hoisted(() => ({
  patch: vi.fn(),
  refresh: vi.fn(),
  toastError: vi.fn(),
}));
const pageState = vi.hoisted(() => ({ data: {} as { effectivePermissions?: string[] } }));

vi.mock("$app/state", () => ({ page: pageState }));
vi.mock("svelte-sonner", () => ({ toast: { error: toastError } }));
vi.mock("#lib/api/generated/uiSettings.generated.remote.js", () => ({
  patchDataQualitySettings: patch,
}));
vi.mock("#lib/api/generated/stepCounts.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getStepCountSources: () => remoteQuery(() => lists.steps, { refresh }) };
});
vi.mock("#lib/api/generated/heartRates.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getHeartRateSources: () => remoteQuery(() => lists.heartRate, { refresh }) };
});

import HealthSourcesCard from "./HealthSourcesCard.svelte";

const newest = "2026-03-02T12:00:00Z";
const google = { dataSource: "google", newest, counts: true };
const glooko = { dataSource: "glooko", newest, counts: true };

describe("HealthSourcesCard", () => {
  beforeEach(() => {
    patch.mockReset().mockResolvedValue({});
    refresh.mockReset().mockResolvedValue(undefined);
    toastError.mockReset();
    pageState.data = { effectivePermissions: ["*"] };
    lists.steps = { sources: [{ ...google, isPreferred: true }, glooko] };
    lists.heartRate = { sources: [] };
  });

  it("saves the chosen source of steps alone, and reads the sources again", async () => {
    await render(HealthSourcesCard);
    await page.getByRole("button", { name: "Steps" }).click();
    await page.getByRole("option", { name: "Glooko" }).click();

    await expect.poll(() => patch.mock.calls).toEqual([[{ healthSources: { steps: "glooko" } }]]);
    await expect.poll(() => refresh.mock.calls.length).toBe(1);
  });

  it("goes back to automatic with an empty choice", async () => {
    lists.steps = {
      chosen: "glooko",
      sources: [{ ...glooko, isChosen: true, isPreferred: true }, google],
    };
    await render(HealthSourcesCard);
    await page.getByRole("button", { name: "Steps" }).click();
    await page.getByRole("option", { name: "Automatic" }).click();

    await expect.poll(() => patch.mock.calls).toEqual([[{ healthSources: { steps: "" } }]]);
  });

  it("says when a save is refused", async () => {
    patch.mockRejectedValue(new Error("down"));
    await render(HealthSourcesCard);
    await page.getByRole("button", { name: "Steps" }).click();
    await page.getByRole("option", { name: "Glooko" }).click();

    await expect.poll(() => toastError.mock.calls.length).toBe(1);
  });

  it("offers no source that cannot be counted, and none without a name, and lists both", async () => {
    lists.steps = {
      sources: [
        { ...google, isPreferred: true },
        { newest, counts: true },
        { dataSource: "xdrip", newest, counts: false },
      ],
    };
    await render(HealthSourcesCard);
    const steps = page.getByTestId("health-source-steps");
    await expect.element(steps.getByText("Records with no source name")).toBeVisible();
    await expect.element(steps.getByText(/running counter/)).toBeVisible();
    await expect.element(steps.getByText("Used first.")).toBeVisible();

    await page.getByRole("button", { name: "Steps" }).click();
    await expect.element(page.getByRole("option", { name: "Google" })).toBeVisible();
    expect(page.getByRole("option").elements()).toHaveLength(2);
  });

  it("keeps a chosen source that has no data, and says so", async () => {
    lists.steps = { chosen: "oura", sources: [{ ...google, isPreferred: true }] };
    await render(HealthSourcesCard);

    await expect.element(page.getByRole("button", { name: "Steps" })).toHaveTextContent("Oura");
    await expect.element(page.getByText(/The chosen source has no data/)).toBeVisible();
  });

  it("shows only what the member can read, and changes nothing for one who cannot save", async () => {
    pageState.data = { effectivePermissions: ["stepcount.read"] };
    await render(HealthSourcesCard);

    await expect.element(page.getByRole("button", { name: "Steps" })).toBeDisabled();
    await expect.element(page.getByTestId("health-source-heartRate")).not.toBeInTheDocument();
  });

  it("is absent without a scope for either", async () => {
    pageState.data = { effectivePermissions: ["glucose.read"] };
    await render(HealthSourcesCard);
    await expect.element(page.getByText("Steps and heart rate")).not.toBeInTheDocument();
  });
});
