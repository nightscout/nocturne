import type {} from "@vitest/browser-playwright";
import { beforeEach, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { HOME_ASSISTANT } from "#lib/constants/home-assistant.js";
import HomeAssistantSteps from "./HomeAssistantSteps.svelte";

vi.mock("$app/state", () => ({ page: { url: new URL("https://sam.example.com/settings?x=1") } }));

const writeText = vi.fn(async (_text: string) => {});
beforeEach(() => {
  writeText.mockReset();
  vi.spyOn(navigator.clipboard, "writeText").mockImplementation(writeText);
});

it("gives the address of the repository and of this site, each with a button that copies it", async () => {
  await render(HomeAssistantSteps);

  await page.getByRole("button", { name: "Copy the address of the repository" }).click();
  await page.getByRole("button", { name: "Copy the address of this site" }).click();

  expect(writeText.mock.calls).toEqual([[HOME_ASSISTANT.repository], ["https://sam.example.com"]]);
});

it("has the Marketplace before HACS, each with its versions", async () => {
  const { container } = await render(HomeAssistantSteps);

  expect(container.textContent!.replace(/\s+/g, " ")).toMatch(
    new RegExp(
      `Home Assistant ${HOME_ASSISTANT.marketplaceFrom} or later: open Settings, and then the Marketplace.*` +
        `Home Assistant ${HOME_ASSISTANT.hacsUntil} or older: in HACS`
    )
  );
});

it("says it when the browser does not copy", async () => {
  writeText.mockRejectedValue(new Error("blocked"));
  await render(HomeAssistantSteps);

  await page.getByRole("button", { name: "Copy the address of this site" }).click();

  await expect
    .element(page.getByRole("status"))
    .toHaveTextContent("The browser did not copy it. Select the address and copy it yourself.");
});
