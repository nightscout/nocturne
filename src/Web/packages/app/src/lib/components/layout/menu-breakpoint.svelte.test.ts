import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it, vi } from "vitest";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { setDefaultFont } from "#lib/test-utils/default-font.js";

vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({
  getSummary: () => remoteQuery(() => ({ current: undefined })),
}));

import Harness from "./MenuHarness.test.svelte";

const menuButton = () => page.getByRole("button", { name: "Toggle sidebar" });
const pages = () => page.getByRole("navigation", { name: "Pages" });

describe.each([
  [16, 767, 768],
  [24, 1151, 1152],
  [12, 575, 576],
])("with a default font of %i px", (font, widestPhone, narrowestDesktop) => {
  afterEach(() => setDefaultFont(16));

  it.each([400, widestPhone])("opens the menu from the header at %i px", async (width) => {
    await setDefaultFont(font);
    await page.viewport(width, 800);
    await render(Harness);

    expect(pages().elements()).toHaveLength(0);
    await menuButton().click();

    await expect.element(pages()).toBeVisible();
  });

  it(`shows the sidebar and no menu button at ${narrowestDesktop} px`, async () => {
    await setDefaultFont(font);
    await page.viewport(narrowestDesktop, 800);
    await render(Harness);

    await expect.element(pages()).toBeVisible();
    expect(menuButton().elements()).toHaveLength(0);
  });
});
