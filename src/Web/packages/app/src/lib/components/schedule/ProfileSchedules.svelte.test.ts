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
});
