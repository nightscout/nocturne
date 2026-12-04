import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import WithTooltipProvider from "#lib/test-stubs/WithTooltipProvider.test-stub.svelte";
import DurationInput from "./duration-input.svelte";

async function typeInto(entry: string) {
  render(WithTooltipProvider, {
    props: { component: DurationInput, componentProps: { id: "duration" } },
  });
  await page.getByRole("textbox").fill(entry);
}

describe("the hours a duration entry works out to", () => {
  it("reads one hour as 1 hour", async () => {
    await typeInto("1h");

    await expect
      .element(page.getByText("1 hour", { exact: true }))
      .toBeVisible();
    expect(document.body.textContent).not.toContain("1 hours");
  });

  it("reads several hours as hours", async () => {
    await typeInto("5h");

    await expect
      .element(page.getByText("5 hours", { exact: true }))
      .toBeVisible();
  });

  it("reads a day and one hour with each count in its own form", async () => {
    await typeInto("49h");

    await expect
      .element(page.getByText("2 days 1 hour", { exact: true }))
      .toBeVisible();
    expect(document.body.textContent).not.toContain("1 hours");
  });

  it("reads whole days as days", async () => {
    await typeInto("3d");

    await expect
      .element(page.getByText("3 days", { exact: true }))
      .toBeVisible();
  });
});
