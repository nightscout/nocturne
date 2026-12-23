import { describe, expect, it } from "vitest";
import { buildRockitConnectPageUrl } from "./rockit-links";

describe("buildRockitConnectPageUrl", () => {
  it("names the connect page, with or without a trailing slash", () => {
    expect(buildRockitConnectPageUrl("https://demo.example")).toBe(
      "https://demo.example/connect/rockit"
    );
    expect(buildRockitConnectPageUrl("https://demo.example/")).toBe(
      "https://demo.example/connect/rockit"
    );
  });
});
