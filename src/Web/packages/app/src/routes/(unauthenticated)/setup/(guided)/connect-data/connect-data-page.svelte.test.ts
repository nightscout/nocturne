import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as appPage } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const site = vi.hoisted(() => ({
  connectors: [] as { id: string; name: string; isConfigured?: boolean }[],
  sources: [] as { sourceType: string }[],
  uploaderSetup: null as { baseUrl: string } | null,
}));
vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<object>()),
  goto: vi.fn(() => Promise.resolve()),
}));
vi.mock("#lib/api/generated/directGrants.generated.remote.js", () => ({
  create: vi.fn().mockResolvedValue({ token: "noc_created" }),
}));
vi.mock("#lib/api/generated/services.generated.remote.js", () => ({
  getUploaderApps: () => remoteQuery(() => [{ id: "loop", name: "Loop" }]),
  getUploaderSetup: () => remoteQuery(() => site.uploaderSetup),
  getActiveDataSources: () => remoteQuery(() => site.sources),
  getServicesOverview: () => remoteQuery(() => ({ availableConnectors: site.connectors })),
}));
vi.mock("#lib/components/connectors/ConnectorSetup.svelte", async () => ({
  default: (await import("#lib/test-stubs/ConnectorSetupComplete.test-stub.svelte")).default,
}));

import { goto } from "$app/navigation";
import { guidePlan } from "#lib/setup-plan/guide-plan.svelte.js";
import { writePlan } from "#lib/setup-plan/plan-storage.js";
import ConnectData from "./+page.svelte";

const list = () => page.getByRole("heading", { name: "Phone apps" });

beforeEach(() => {
  appPage.state = {};
  appPage.data = {};
});
afterEach(() => {
  site.connectors = [];
  site.sources = [];
  site.uploaderSetup = null;
  writePlan(null);
  guidePlan.restore();
  appPage.state = {};
  appPage.data = {};
});

describe("connect data", () => {
  it("shows the list to a person who comes for no source", async () => {
    await render(ConnectData);
    await expect.element(list()).toBeVisible();
  });

  it("opens the connector that a link of the plan asked for", async () => {
    appPage.state = { connectSource: "glooko" };
    await render(ConnectData);
    await expect.element(page.getByTestId("connector-id")).toHaveTextContent("glooko");
  });

  it("opens the app that a link of the plan asked for", async () => {
    appPage.state = { connectSource: "loop" };
    await render(ConnectData);
    await expect.element(page.getByRole("button", { name: "Back to data sources" })).toBeVisible();
    await expect.element(list()).not.toBeInTheDocument();
  });

  it("goes back to setup from an app that sends data, and says so", async () => {
    site.sources = [{ sourceType: "loop" }];
    site.uploaderSetup = { baseUrl: "https://demo.example" };
    appPage.state = { connectSource: "loop" };
    await render(ConnectData);
    await page.getByRole("button", { name: "Back to setup" }).click();
    expect(goto).toHaveBeenCalledExactlyOnceWith("/setup");
  });

  it("shows the list for a source that it does not know", async () => {
    appPage.state = { connectSource: "<b>x</b>" };
    await render(ConnectData);
    await expect.element(list()).toBeVisible();
  });

  it("does not open an app for a session that must sign in again for it", async () => {
    appPage.state = { connectSource: "loop" };
    appPage.data = { isHandedOffSession: true };
    await render(ConnectData);
    await expect.element(page.getByText("Sign in again to connect an app.")).toBeVisible();
  });

  it.each([
    ["dexcom", 1],
    ["glooko", 0],
  ])("keeps the badge where the person signs in to %s", async (source, marks) => {
    site.connectors = [
      { id: "dexcom", name: "Dexcom" },
      { id: "glooko", name: "Glooko" },
    ];
    appPage.data = { user: { subjectId: "subject-1" } };
    writePlan({ ids: ["dexcom"], acceptedBy: "subject-1" });
    guidePlan.restore();
    appPage.state = { connectSource: source };
    await render(ConnectData);

    await expect.element(page.getByTestId("connector-id")).toHaveTextContent(source);
    expect(page.getByText("From your plan").elements()).toHaveLength(marks);
  });

  it.each([
    ["marks the app of a plan, and not what it covers", false, 1],
    ["marks no app while Nightscout is connected", true, 0],
  ])("%s", async (_, isConfigured, marks) => {
    site.connectors = [
      { id: "dexcom", name: "Dexcom" },
      { id: "nightscout", name: "Nightscout", isConfigured },
    ];
    appPage.data = { user: { subjectId: "subject-1" } };
    writePlan({ ids: ["dexcom", "loop"], acceptedBy: "subject-1" });
    guidePlan.restore();
    await render(ConnectData);

    await expect.element(page.getByRole("button", { name: /Loop/ })).toBeVisible();
    expect(page.getByText("From your plan").elements()).toHaveLength(marks);
  });
});
