import { describe, it, expect } from "vitest";
import { lastLowCoverMessage } from "./lastLowCover.svelte";

describe("lastLowCoverMessage", () => {
  it("warns that no low alert will remain", () => {
    expect(lastLowCoverMessage()).toBe(
      "This is the only rule that alerts for low glucose. No alert for low glucose will remain."
    );
  });
});
