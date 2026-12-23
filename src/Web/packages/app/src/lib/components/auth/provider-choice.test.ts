import { describe, expect, it } from "vitest";
import { choiceKey, choiceLinkAddress, choiceSignInAddress } from "./provider-choice";

const RELAY = "7c1d2e3f-0000-4000-8000-000000000002";

function query(address: string): Record<string, string> {
  return Object.fromEntries(new URL(address, "https://site.example").searchParams);
}

describe("provider choices", () => {
  it("keys each upstream of one provider apart", () => {
    expect(choiceKey({ id: RELAY, upstream: "github" })).not.toBe(
      choiceKey({ id: RELAY, upstream: "discord" })
    );
    expect(choiceKey({ id: RELAY })).not.toBe(choiceKey({ id: RELAY, upstream: "github" }));
  });

  it("signs in through the upstream a relay choice names", () => {
    const address = choiceSignInAddress({ id: RELAY, upstream: "github" }, "/reports");

    expect(address.startsWith("/api/auth/oidc/login?")).toBe(true);
    expect(query(address)).toEqual({ provider: RELAY, upstream: "github", returnUrl: "/reports" });
  });

  it("sends no upstream for a choice without one, and no return address unless given", () => {
    expect(query(choiceSignInAddress({ id: RELAY }))).toEqual({ provider: RELAY });
  });

  it("links through the upstream a relay choice names", () => {
    const address = choiceLinkAddress({ id: RELAY, upstream: "discord" }, "/settings/account");

    expect(address.startsWith("/api/auth/oidc/link?")).toBe(true);
    expect(query(address)).toEqual({
      provider: RELAY,
      upstream: "discord",
      returnUrl: "/settings/account",
    });
  });
});
