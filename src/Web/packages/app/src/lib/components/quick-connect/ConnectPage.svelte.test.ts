import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import PreludePage from "../../../routes/(fullscreen)/connect/prelude/+page.svelte";
import XdripPage from "../../../routes/(fullscreen)/connect/xdrip/+page.svelte";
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
    ["xdrip", XdripPage, appDeepLink(XDRIP, window.location.origin)],
    ["prelude", PreludePage, appDeepLink(PRELUDE, window.location.origin)],
  ])("opens the app at once from /connect/%s", async (_id, Page, deepLink) => {
    const opened: string[] = [];
    const record = (event: NavigateEvent) => {
      opened.push(event.destination.url);
      event.preventDefault();
    };
    window.navigation.addEventListener("navigate", record);
    try {
      await render(Page, {});
      await expect.poll(() => opened).toEqual([deepLink]);
    } finally {
      window.navigation.removeEventListener("navigate", record);
    }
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
