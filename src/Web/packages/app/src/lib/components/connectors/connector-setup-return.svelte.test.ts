import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { answerRemotes, answers, sent } from "#lib/test-stubs/kit-remote.js";

vi.mock(
  "../../../../node_modules/@sveltejs/kit/src/runtime/client/client.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).router
);
vi.mock(
  "../../../../node_modules/@sveltejs/kit/src/runtime/app/state/client.svelte.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).state
);
vi.mock(
  "../../../../node_modules/@sveltejs/kit/src/runtime/app/paths/client.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).paths
);
vi.mock("#lib/api/generated/configurations.generated.remote.js", async () =>
  (await import("#lib/test-stubs/kit-remote.js")).remoteModule({
    queries: [
      "getAllConnectorStatus",
      "getSchema",
      "getConfiguration",
      "getEffectiveConfiguration",
    ],
    commands: ["saveConfiguration", "saveSecrets", "setActive", "getPeople", "deleteConfiguration"],
  })
);
vi.mock("#lib/api/generated/services.generated.remote.js", async () =>
  (await import("#lib/test-stubs/kit-remote.js")).remoteModule({
    queries: ["getServicesOverview", "getConnectorCapabilities", "getConnectorDataSummary"],
    commands: ["deleteConnectorData"],
  })
);
vi.mock("#lib/api/generated/myPermissions.generated.remote.js", async () =>
  (await import("#lib/test-stubs/kit-remote.js")).remoteModule({ queries: ["getMyPermissions"] })
);

import ConnectorSetup from "./ConnectorSetup.svelte";

let remotes: ReturnType<typeof answerRemotes>;

beforeEach(() => {
  remotes = answerRemotes();
  Object.assign(answers, {
    getMyPermissions: { scopes: ["tenant.settings"], refusedAsDemoSubject: false },
    getAllConnectorStatus: [],
    getSchema: { type: "object", properties: { url: { type: "string", title: "URL" } } },
    getConfiguration: { configuration: { url: "https://one.example" } },
    getEffectiveConfiguration: {},
    getServicesOverview: { availableConnectors: [{ id: "nightscout", name: "Nightscout" }] },
    getConnectorCapabilities: { supportedDataTypes: ["Glucose"] },
    getConnectorDataSummary: { total: 0 },
  });
});
afterEach(() => remotes.stop());

it("asks for a connector again when it is selected again from the list", async () => {
  await render(ConnectorSetup, {});
  const connector = page.getByText("Nightscout", { exact: true }).first();
  await connector.click();
  await expect.element(page.getByRole("textbox")).toHaveValue("https://one.example");

  await page.getByRole("button", { name: "Back to connectors" }).click();
  await expect.element(connector).toBeVisible();
  for (let i = 0; i < 3; i++) {
    await cdp().send("HeapProfiler.collectGarbage");
    await new Promise((resolve) => setTimeout(resolve, 100));
  }

  const before = sent.length;
  await connector.click();
  await expect
    .poll(() => sent.slice(before).sort())
    .toEqual([
      "getConfiguration",
      "getConnectorCapabilities",
      "getConnectorDataSummary",
      "getEffectiveConfiguration",
      "getSchema",
    ]);
});
