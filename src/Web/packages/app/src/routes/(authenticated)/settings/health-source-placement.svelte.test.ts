import { render } from "vitest-browser-svelte";
import { page as browser } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page } from "$app/state";
import { GoogleHealthConnectionState, type HealthSourceList } from "@nocturne/api-client";
import { googleHealthMocks } from "#lib/test-stubs/google-health.js";

const steps: HealthSourceList = {
  sources: [
    { dataSource: "google-health-connector", counts: true, isPreferred: true },
    { dataSource: "glooko-connector", counts: true },
  ],
};

vi.mock("#lib/api/generated/stepCounts.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getStepCountSources: () => remoteQuery(() => steps) };
});
vi.mock("#lib/api/generated/heartRates.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getHeartRateSources: () => remoteQuery(() => ({ sources: [] })) };
});
vi.mock(
  "#lib/api/generated/googleHealths.generated.remote.js",
  () => import("#lib/test-stubs/google-health.js")
);
vi.mock("#lib/api/generated/myPermissions.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return { getMyPermissions: () => remoteQuery(() => ({ scopes: ["*"] })) };
});
vi.mock("#lib/components/connectors/ConnectorSetup.svelte", async () => ({
  default: (await import("#lib/test-stubs/ConnectorSetup.test-stub.svelte")).default,
}));
vi.mock("./connectors/[connector]/RepullHistoryCard.svelte", () => ({ default: () => {} }));
vi.mock("#lib/components/settings/DataMaintenanceCard.svelte", () => ({ default: () => {} }));
vi.mock("#lib/api/ui-settings.remote.js", async () => {
  const { remoteQueryError } = await import("#lib/test-stubs/remote-resource.js");
  return { getUiSettings: () => remoteQueryError(new Error("down")) };
});
vi.mock("#lib/api/generated/uiSettings.generated.remote.js", () => ({
  patchDataQualitySettings: vi.fn(),
}));

import ConnectorPage from "./connectors/[connector]/+page.svelte";
import GoogleHealthPage from "./connectors/google-health/google-health-page.svelte";
import DataQualityPage from "./data-quality/+page.svelte";

describe("where the source of steps and heart rate shows", () => {
  beforeEach(() => {
    page.data = { effectivePermissions: ["*"] } as typeof page.data;
  });

  it("is on the page of a connector that is one of the sources, and not on another", async () => {
    page.params = { connector: "glooko" };
    const glooko = await render(ConnectorPage);
    await expect.element(browser.getByTestId("health-source-note")).toBeVisible();
    await glooko.unmount();

    page.params = { connector: "dexcom" };
    await render(ConnectorPage);
    await expect.element(browser.getByTestId("health-source-note")).not.toBeInTheDocument();
  });

  it("is on the Google Health page", async () => {
    googleHealthMocks.status.mockResolvedValue({
      available: true,
      configured: true,
      connected: true,
      connectionState: GoogleHealthConnectionState.Active,
      selectedTypes: ["steps"],
      categories: [],
    });
    await render(GoogleHealthPage);
    await expect.element(browser.getByTestId("health-source-note")).toBeVisible();
  });

  it("can be chosen on the Data quality page, also when the settings do not load", async () => {
    await render(DataQualityPage);
    await expect.element(browser.getByRole("button", { name: /^Steps / })).toBeEnabled();
  });
});
