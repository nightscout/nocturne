import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import ConnectPage from "./ConnectPage.svelte";
import { PRELUDE, XDRIP, appDeepLink } from "./quick-connect-apps.svelte.js";

describe("the page a pairing QR code opens", () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it.each([
    [XDRIP, "In xDrip+, go to Settings > Cloud Upload > Nocturne, enter this URL:"],
    [PRELUDE, "In Prelude, open Settings > Account > Connect with QR"],
  ])("offers $name again, and its manual steps, when the app does not open", async (app, step) => {
    await render(ConnectPage, { app });
    await expect.element(page.getByText(`Opening ${app.name}`)).toBeVisible();

    await vi.advanceTimersByTimeAsync(2_000);

    await expect
      .element(page.getByRole("link", { name: `Open in ${app.name}` }))
      .toHaveAttribute("href", appDeepLink(app, window.location.origin));
    await expect.element(page.getByText(step)).toBeVisible();
    await expect
      .element(page.getByRole("link", { name: `Download ${app.name}` }))
      .toHaveAttribute("href", app.downloadUrl);
  });
});
