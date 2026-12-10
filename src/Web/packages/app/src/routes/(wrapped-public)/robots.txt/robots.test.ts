import { describe, expect, it } from "vitest";
import { GET } from "./+server";

describe("robots.txt on the wrapped host", () => {
  it("allows every crawler, so link previews can be fetched", async () => {
    const response = await (GET as unknown as () => Promise<Response>)();
    expect(response.headers.get("content-type")).toContain("text/plain");
    expect(await response.text()).toBe("User-agent: *\nAllow: /\n");
  });
});
