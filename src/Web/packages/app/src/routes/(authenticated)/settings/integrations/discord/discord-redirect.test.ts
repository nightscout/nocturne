import { describe, expect, it } from "vitest";
import { load } from "./+page";

describe("the former Discord settings page", () => {
  it("sends a visitor to the chat accounts page, with the query kept", async () => {
    const url = new URL("https://sleepy.nocturne.test/settings/integrations/discord?from=bot");

    await expect(load({ url } as Parameters<typeof load>[0])).rejects.toMatchObject({
      status: 308,
      location: "/settings/integrations/chat?from=bot",
    });
  });
});
