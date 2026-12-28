import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";

vi.mock("#lib/api/generated/profiles.generated.remote.js", () => ({
  editProfile: vi.fn(),
  getProfileSummary: vi.fn(),
}));

import ProfileSchedules from "./ProfileSchedules.svelte";

describe("ProfileSchedules", () => {
  it("locks the other schedules only while an editor is open", async () => {
    await render(ProfileSchedules, { profileName: "Mine", versionId: "v1" });
    const others = ["Set a carb ratio", "Set the insulin sensitivity", "Set the target range"];

    await page.getByRole("button", { name: "Set the basal rates" }).click();
    for (const name of others)
      await expect.element(page.getByRole("button", { name })).toBeDisabled();

    await page.getByRole("button", { name: "Cancel" }).click();
    for (const name of [...others, "Set the basal rates"])
      await expect.element(page.getByRole("button", { name })).toBeEnabled();
  });

  it("unlocks when the person leaves the profile with an editor open and comes back", async () => {
    const view = await render(ProfileSchedules, { profileName: "Mine", versionId: "v1" });
    await page.getByRole("button", { name: "Set the basal rates" }).click();

    await view.rerender({ profileName: "Weekend", versionId: "w1" });
    await expect.element(page.getByRole("button", { name: "Set a carb ratio" })).toBeEnabled();
    await view.rerender({ profileName: "Mine", versionId: "v1" });

    await expect.element(page.getByRole("button", { name: "Set the basal rates" })).toBeEnabled();
    await expect.element(page.getByRole("button", { name: "Set a carb ratio" })).toBeEnabled();
  });

  it("locks the insulin action time with the schedules, and shows its card only when it is given", async () => {
    const view = await render(ProfileSchedules, { profileName: "Mine", versionId: "v1" });
    expect(page.getByTestId("profile-action-time").elements()).toHaveLength(0);

    await view.rerender({ actionTime: {} });
    const setTime = page.getByRole("button", { name: "Set the insulin action time" });
    await page.getByRole("button", { name: "Set the basal rates" }).click();
    await expect.element(setTime).toBeDisabled();
    await page.getByRole("button", { name: "Cancel" }).click();

    await setTime.click();
    await expect.element(page.getByRole("button", { name: "Set a carb ratio" })).toBeDisabled();
    await view.rerender({ profileName: "Weekend", versionId: "w1" });
    await expect.element(page.getByRole("button", { name: "Set a carb ratio" })).toBeEnabled();
    await expect.element(setTime).toBeEnabled();
  });
});
