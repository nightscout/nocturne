import { render } from "vitest-browser-svelte";
import { page as browser } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import { page } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

vi.mock("#lib/api/generated/services.generated.remote.js", () => ({
  getConnectorCapabilities: () => remoteQuery(() => ({ supportedDataTypes: ["Glucose"] })),
  resetConnectorCursor: vi.fn(),
}));
vi.mock("#lib/api/generated/myPermissions.generated.remote.js", () => ({
  getMyPermissions: () =>
    remoteQuery(() => ({ scopes: ["tenant.settings"], refusedAsDemoSubject: false })),
}));
vi.mock("#lib/components/connectors/ConnectorSetup.svelte", async () => ({
  default: (await import("#lib/test-stubs/ConnectorSetup.test-stub.svelte")).default,
}));

import ConnectorPage from "./+page.svelte";

async function openPage(effectivePermissions: string[]) {
  page.params = { connector: "mylife" };
  page.data = { effectivePermissions };
  await render(ConnectorPage);
}

describe("the link to Fill in missing history", () => {
  it.each(["*", "admin"])("goes to the card for a reader with %s", async (permission) => {
    await openPage([permission]);

    const link = browser.getByRole("link", { name: "history link" });
    await expect.element(link).toBeVisible();
    const target = document.querySelector(link.element().getAttribute("href")!);
    expect(target).toBe(browser.getByTestId("repull-history").element());
  });

  it("is an owner to ask for a reader who does not get the card", async () => {
    await openPage(["glucose.read"]);

    await expect.element(browser.getByRole("link", { name: "Back to connectors" })).toBeVisible();
    await expect.element(browser.getByText("history needs an owner")).toBeVisible();
    expect(browser.getByRole("link", { name: "history link" }).elements()).toHaveLength(0);
    expect(browser.getByTestId("repull-history").elements()).toHaveLength(0);
  });
});
