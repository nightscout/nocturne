import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { HealthSourceList } from "@nocturne/api-client";

const lists = vi.hoisted(() => ({
  steps: {} as HealthSourceList,
  heartRate: {} as HealthSourceList,
}));
const pageState = vi.hoisted(() => ({ data: {} as { effectivePermissions?: string[] } }));

vi.mock("$app/state", () => ({ page: pageState }));
vi.mock("#lib/api/generated/stepCounts.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getStepCountSources: () => remoteQuery(() => lists.steps) };
});
vi.mock("#lib/api/generated/heartRates.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getHeartRateSources: () => remoteQuery(() => lists.heartRate) };
});

import HealthSourceNote from "./HealthSourceNote.svelte";

const both: HealthSourceList = {
  sources: [
    { dataSource: "google-health-connector", counts: true, isPreferred: true },
    { dataSource: "glooko-connector", counts: true },
  ],
};

describe("HealthSourceNote", () => {
  beforeEach(() => {
    pageState.data = { effectivePermissions: ["*"] };
    lists.steps = both;
    lists.heartRate = {
      sources: [{ dataSource: "glooko-connector", counts: true, isPreferred: true }],
    };
  });

  it("names the source in use where the connector is one of several, and links to the choice", async () => {
    await render(HealthSourceNote, { dataSource: "glooko-connector" });
    const note = page.getByTestId("health-source-note");
    await expect
      .element(note.getByRole("listitem"))
      .toHaveTextContent("Steps: Google Health Connector");
    await expect.element(note.getByRole("link")).toHaveAttribute("href", "/settings/data-quality");
  });

  it("shows on the page of the connector that copied the sources of another Nocturne", async () => {
    lists.steps = {
      sources: [
        {
          dataSource: "nocturne-remote-connector/google-health-connector",
          counts: true,
          isPreferred: true,
        },
        { dataSource: "nocturne-remote-connector/xdrip", counts: true },
      ],
    };
    await render(HealthSourceNote, { dataSource: "nocturne-remote-connector" });
    await expect
      .element(page.getByTestId("health-source-note").getByRole("listitem"))
      .toHaveTextContent("Steps: Google Health Connector (from the followed Nocturne)");
  });

  it("names the source without the link to a member who cannot change it", async () => {
    pageState.data = { effectivePermissions: ["stepcount.read"] };
    await render(HealthSourceNote, { dataSource: "glooko-connector" });
    await expect.element(page.getByTestId("health-source-note")).toBeVisible();
    await expect.element(page.getByRole("link")).not.toBeInTheDocument();
  });

  it.each([
    ["a connector that sent none of it", "oura-connector", ["*"]],
    ["a member who cannot read it", "glooko-connector", ["glucose.read"]],
  ])("shows nothing for %s", async (_, dataSource, effectivePermissions) => {
    pageState.data = { effectivePermissions };
    await render(HealthSourceNote, { dataSource });
    await expect.element(page.getByTestId("health-source-note")).not.toBeInTheDocument();
  });
});
