import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { page as appPage } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

vi.mock("#lib/api/generated/services.generated.remote.js", () => ({
  getUploaderApps: () => remoteQuery(() => [{ id: "loop", name: "Loop" }]),
  getUploaderSetup: () => remoteQuery(() => null),
  getActiveDataSources: () => remoteQuery(() => []),
  getServicesOverview: () => remoteQuery(() => ({ availableConnectors: [] })),
}));
vi.mock("#lib/components/connectors/ConnectorSetup.svelte", async () => ({
  default: (await import("#lib/test-stubs/ConnectorSetupComplete.test-stub.svelte")).default,
}));

import ConnectData from "./+page.svelte";

const list = () => page.getByRole("heading", { name: "Phone apps" });

beforeEach(() => {
  appPage.state = {};
  appPage.data = {};
});
afterEach(() => {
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
});
