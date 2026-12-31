import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import { followerRole } from "#lib/test-stubs/follower-role.js";
import { roleSummary } from "./role-summary.svelte.js";
import RoleSummary from "./RoleSummary.svelte";

describe("RoleSummary", () => {
  it("shows a permission that an edit gave the role as one more item of the same kind", async () => {
    const permissions = [...(followerRole.permissions ?? []), "sleep.read"];
    await render(RoleSummary, { summary: roleSummary({ ...followerRole, permissions })! });

    const look = (text: string) => {
      const item = page.getByRole("listitem").filter({ hasText: text }).element();
      const { fontSize, lineHeight, color, listStyleType } = getComputedStyle(item);
      const { left } = item.getBoundingClientRect();
      return { fontSize, lineHeight, color, listStyleType, left };
    };
    await expect.element(page.getByText("View sleep data")).toBeVisible();
    expect(look("Body weight").listStyleType).toBe("disc");
    expect(look("View sleep data")).toEqual(look("Body weight"));
  });
});
