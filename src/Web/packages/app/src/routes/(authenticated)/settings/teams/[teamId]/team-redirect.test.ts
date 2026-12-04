import { isRedirect } from "@sveltejs/kit";
import { describe, expect, it } from "vitest";
import { load } from "./+page.js";

describe("the old address of a team's page", () => {
  it("sends the visitor to the team's page under People for good", async () => {
    const event = { params: { teamId: "t1" } } as unknown as Parameters<typeof load>[0];

    let thrown: unknown;
    try {
      await load(event);
    } catch (error) {
      thrown = error;
    }

    expect(isRedirect(thrown)).toBe(true);
    expect(thrown).toMatchObject({ status: 308, location: "/people/teams/t1" });
  });
});
