import { describe, expect, it } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import ProfileIconPicker from "./ProfileIconPicker.svelte";

describe("ProfileIconPicker", () => {
  it("renders its trigger as one button that opens the picker", async () => {
    await render(ProfileIconPicker, { selectedIcon: "heart" });

    const trigger = page.getByRole("button", { name: "Heart" });
    await expect.element(trigger).toBeVisible();
    expect(trigger.getByRole("button").elements()).toHaveLength(0);

    await trigger.click();

    await expect.element(trigger).toHaveAttribute("aria-expanded", "true");
    await expect.element(page.getByText("Select an icon")).toBeVisible();
  });

  it("names the icon picked and each icon offered", async () => {
    await render(ProfileIconPicker, { selectedIcon: "heart-pulse" });

    await page.getByRole("button", { name: "Heart pulse", exact: true }).click();

    await expect.element(page.getByRole("radio", { name: "Syringe", exact: true })).toBeVisible();
    await expect
      .element(page.getByRole("radio", { name: "Trending up", exact: true }))
      .toBeVisible();
  });
});
