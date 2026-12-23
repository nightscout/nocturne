import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { afterEach, describe, expect, it } from "vitest";
import Probe from "./ServerRenderedProbe.test.svelte";

const probe = () => page.getByTestId("probe");

describe("rendersServerHtml and pastHydration", () => {
  afterEach(() => {
    delete document.documentElement.dataset.hydrated;
  });

  it("render what the server did until the root layout marks hydration over, then follow the device", async () => {
    await render(Probe);

    await expect.element(probe()).toHaveAttribute("data-server", "true");
    await expect.element(probe()).toHaveAttribute("data-first", "false");
    await expect.element(probe()).toHaveAttribute("data-past", "true");
  });

  it("follow the device from the start for a component created after hydration", async () => {
    document.documentElement.dataset.hydrated = "";

    await render(Probe);

    await expect.element(probe()).toHaveAttribute("data-server", "false");
    await expect.element(probe()).toHaveAttribute("data-first", "true");
    await expect.element(probe()).toHaveAttribute("data-past", "true");
  });
});
