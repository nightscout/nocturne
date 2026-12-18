import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  DISCORD_LINK_LIFETIME_MS,
  RELAY_DISCORD_LIFETIME_MS,
  signRelayDiscordState,
  verifyRelayDiscordState,
  signDiscordLinkClaim,
  signDiscordLinkState,
  verifyDiscordLinkClaim,
  verifyDiscordLinkState,
} from "./oauth-state";

const discord_user = { id: "123456789012345678", username: "sleepy" };

beforeEach(() => {
  vi.stubEnv("INSTANCE_KEY", "a-test-instance-key-of-length");
});

afterEach(() => {
  vi.unstubAllEnvs();
  vi.useRealTimers();
});

function startedBy(subjectId: string, slug = "sleepy") {
  const { state, nonce } = signDiscordLinkState(slug, subjectId);
  const claim = signDiscordLinkClaim(verifyDiscordLinkState(state)!, discord_user);
  return { state, nonce, claim };
}

describe("the Discord link claim", () => {
  it("is redeemable by the member who started it, in the browser holding its nonce", () => {
    const { nonce, claim } = startedBy("member-a");

    expect(
      verifyDiscordLinkClaim(claim, { slug: "sleepy", subjectId: "member-a", nonce })
    ).toMatchObject({ discordUserId: discord_user.id, discordUsername: "sleepy" });
  });

  it("is not redeemable in a browser that holds another flow's nonce", () => {
    const { claim } = startedBy("member-a");
    const { nonce: other_nonce } = startedBy("member-a");

    expect(
      verifyDiscordLinkClaim(claim, { slug: "sleepy", subjectId: "member-a", nonce: other_nonce })
    ).toBeNull();
  });

  it("is not redeemable by a different member", () => {
    const { nonce, claim } = startedBy("member-a");

    expect(
      verifyDiscordLinkClaim(claim, { slug: "sleepy", subjectId: "member-b", nonce })
    ).toBeNull();
  });

  it("is not redeemable on a different tenant", () => {
    const { nonce, claim } = startedBy("member-a", "other");

    expect(
      verifyDiscordLinkClaim(claim, { slug: "sleepy", subjectId: "member-a", nonce })
    ).toBeNull();
  });

  it("does not accept the state in its place", () => {
    const { state, nonce } = startedBy("member-a");

    expect(
      verifyDiscordLinkClaim(state, { slug: "sleepy", subjectId: "member-a", nonce })
    ).toBeNull();
  });

  it("does not accept a claim whose payload was altered", () => {
    const { nonce, claim } = startedBy("member-a");
    const [payload, sig] = claim.split(".");
    const altered = JSON.parse(Buffer.from(payload!, "base64url").toString("utf-8"));
    altered.discordUserId = "999";
    const forged = `${Buffer.from(JSON.stringify(altered)).toString("base64url")}.${sig}`;

    expect(
      verifyDiscordLinkClaim(forged, { slug: "sleepy", subjectId: "member-a", nonce })
    ).toBeNull();
  });

  it("expires", () => {
    vi.useFakeTimers();
    const { nonce, claim } = startedBy("member-a");
    vi.advanceTimersByTime(DISCORD_LINK_LIFETIME_MS + 1);

    expect(
      verifyDiscordLinkClaim(claim, { slug: "sleepy", subjectId: "member-a", nonce })
    ).toBeNull();
  });
});

describe("the relayed Discord sign-in state", () => {
  const binding = (nonce: string, subjectId = "018f2a1b-3c4d-7000-8000-a1b2c3d4e5f6") => ({
    slug: "sleepy",
    subjectId,
    nonce,
  });

  it("fits the 128 printable characters Nocturne Relay carries", () => {
    const { state } = signRelayDiscordState(
      "install",
      "a-tenant-slug-as-long-as-a-tenant-slug-may-be-sixty-three-chars",
      "018f2a1b-3c4d-7000-8000-a1b2c3d4e5f6"
    );

    expect(state.length).toBeLessThanOrEqual(128);
    expect(state).toMatch(/^[!-~]+$/);
  });

  it.each(["link", "install"] as const)(
    "names its purpose, %s, to the member who started it",
    (purpose) => {
      const { state, nonce } = signRelayDiscordState(purpose, "sleepy", binding("").subjectId);

      expect(verifyRelayDiscordState(state, binding(nonce))).toBe(purpose);
    }
  );

  it("is refused for another member, tenant or browser", () => {
    const { state, nonce } = signRelayDiscordState("link", "sleepy", binding("").subjectId);
    const { nonce: otherNonce } = signRelayDiscordState("link", "sleepy", binding("").subjectId);

    expect(verifyRelayDiscordState(state, binding(nonce, "someone-else"))).toBeNull();
    expect(verifyRelayDiscordState(state, { ...binding(nonce), slug: "other" })).toBeNull();
    expect(verifyRelayDiscordState(state, binding(otherNonce))).toBeNull();
  });

  it("is refused with its purpose changed", () => {
    const { state, nonce } = signRelayDiscordState("link", "sleepy", binding("").subjectId);

    expect(verifyRelayDiscordState(`i${state.slice(1)}`, binding(nonce))).toBeNull();
  });

  it("is refused once it has expired", () => {
    vi.useFakeTimers();
    const { state, nonce } = signRelayDiscordState("link", "sleepy", binding("").subjectId);

    vi.advanceTimersByTime(RELAY_DISCORD_LIFETIME_MS + 1_000);

    expect(verifyRelayDiscordState(state, binding(nonce))).toBeNull();
  });

  it.each(["", "l", "l.x.y", "l.x.y.z.w", "x.mj1abc.n.s"])("is refused in the form %j", (state) => {
    expect(verifyRelayDiscordState(state, binding("n"))).toBeNull();
  });
});
