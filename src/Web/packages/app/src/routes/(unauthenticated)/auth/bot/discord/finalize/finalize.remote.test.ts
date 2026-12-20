import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { isHttpError } from "@sveltejs/kit";
import { errorStatus } from "#lib/forms/submit-error.js";
import {
  DISCORD_LINK_COOKIE,
  signDiscordLinkClaim,
  signDiscordLinkState,
  signRelayDiscordState,
  verifyDiscordLinkState,
} from "#lib/server/bot/oauth-state.js";

let event: Record<string, unknown>;

vi.mock("$app/server", async () =>
  (await import("#lib/test-utils/app-server-stub.js")).appServerStub(() => event)
);

// The bot's package entry loads every adapter, whose peers may not be linked here.
vi.mock("@nocturne/bot", () => ({
  platformHandle: (_platform: string, candidate: unknown) =>
    typeof candidate === "string" && /^[a-z0-9_.]{2,32}$/.test(candidate) ? candidate : null,
}));

const create_pending = vi.fn();
vi.mock("#lib/server/bot/api-client.js", () => ({
  buildScopedBotApiClient: () => ({ pendingLinks: { create: create_pending } }),
}));

const { confirmDiscordLink, confirmRelayDiscordLink, getDiscordLinkClaim, getRelayDiscordClaim } =
  await import("./finalize.remote");

const read_relay_claim = vi.fn();

const discord_user = { id: "123456789012345678", username: "linked-account" };

function browser(cookie: string | undefined, subjectId = "member-a") {
  const jar = new Map(cookie ? [[DISCORD_LINK_COOKIE, cookie]] : []);
  const claim_link = vi.fn().mockResolvedValue({ label: "sleepy", displayName: "Sleepy" });
  event = {
    request: new Request("https://sleepy.nocturne.test/auth/bot/discord/finalize", {
      headers: { "x-forwarded-host": "sleepy.nocturne.test" },
    }),
    locals: {
      isAuthenticated: true,
      user: { subjectId },
      apiClient: {
        chatIdentity: { claimLink: claim_link },
        relayDiscord: { readRelayDiscordClaim: read_relay_claim },
      },
    },
    cookies: {
      get: (name: string) => jar.get(name),
      delete: (name: string) => jar.delete(name),
    },
    fetch,
  };
  return { jar, claim_link };
}

function startFlow(subjectId = "member-a") {
  const { state, nonce } = signDiscordLinkState("sleepy", subjectId);
  return { nonce, claim: signDiscordLinkClaim(verifyDiscordLinkState(state)!, discord_user) };
}

async function rejectionStatus(call: () => Promise<unknown>): Promise<number | undefined> {
  try {
    await call();
  } catch (rejection) {
    return errorStatus(rejection);
  }
  throw new Error("expected the call to reject");
}

beforeEach(() => {
  vi.stubEnv("INSTANCE_KEY", "a-test-instance-key-of-length");
  vi.stubEnv("BASE_DOMAIN", "nocturne.test");
  create_pending.mockReset().mockResolvedValue({ token: "pending-token" });
  read_relay_claim.mockReset().mockResolvedValue({
    purpose: "link",
    userId: "123456789012345678",
    username: "dana",
  });
});

afterEach(() => {
  vi.unstubAllEnvs();
});

describe("finalizing a Discord link", () => {
  it("names the Discord account to the member who started the flow", async () => {
    const { nonce, claim } = startFlow();
    browser(nonce);

    await expect(getDiscordLinkClaim(claim)).resolves.toEqual({
      discordUsername: "linked-account",
    });
  });

  it("links the account only after the member confirms, then forgets the flow", async () => {
    const { nonce, claim } = startFlow();
    const { jar, claim_link } = browser(nonce);

    await expect(confirmDiscordLink(claim)).resolves.toEqual({
      label: "sleepy",
      displayName: "Sleepy",
    });

    expect(create_pending).toHaveBeenCalledExactlyOnceWith(
      "discord",
      discord_user.id,
      discord_user.username,
      "sleepy",
      "oauth2-finalize"
    );
    expect(claim_link).toHaveBeenCalledExactlyOnceWith({ token: "pending-token" });
    expect(jar.has(DISCORD_LINK_COOKIE)).toBe(false);
  });

  it.each([
    ["holds no link cookie", undefined],
    ["holds another flow's link cookie", "a-different-nonce"],
  ])("links nothing in a browser that %s", async (_name, cookie) => {
    const { claim } = startFlow();
    const { claim_link } = browser(cookie);

    await expect(getDiscordLinkClaim(claim)).resolves.toBeNull();
    await expect(rejectionStatus(() => confirmDiscordLink(claim))).resolves.toBe(400);
    expect(create_pending).not.toHaveBeenCalled();
    expect(claim_link).not.toHaveBeenCalled();
  });

  it("links nothing for a member other than the one who started the flow", async () => {
    const { nonce, claim } = startFlow("member-a");
    const { claim_link } = browser(nonce, "member-b");

    await expect(rejectionStatus(() => confirmDiscordLink(claim))).resolves.toBe(400);
    expect(claim_link).not.toHaveBeenCalled();
  });

  it.each([
    ["the chat account is linked to another member", 409],
    ["the API refuses the pending token", 400],
  ])("answers %s with the API's status, which reaches the page", async (_name, status) => {
    const { nonce, claim } = startFlow();
    const { jar, claim_link } = browser(nonce);
    claim_link.mockRejectedValue({ status, title: "Refused", detail: "refused" });

    const rejection = await confirmDiscordLink(claim).catch((err: unknown) => err);

    expect(isHttpError(rejection, status)).toBe(true);
    expect(jar.has(DISCORD_LINK_COOKIE)).toBe(true);
  });

  it("answers a session that started from a sign-in link with its problem code", async () => {
    const { nonce, claim } = startFlow();
    const { claim_link } = browser(nonce);
    claim_link.mockRejectedValue({ status: 403, title: "Forbidden", code: "sign_in_required" });

    const rejection = await confirmDiscordLink(claim).catch((err: unknown) => err);

    expect(isHttpError(rejection, 403)).toBe(true);
    expect((rejection as { body: { code?: string } }).body.code).toBe("sign_in_required");
  });

  it("answers any other API failure with a 500, and keeps the flow", async () => {
    vi.spyOn(console, "error").mockImplementation(() => {});
    const { nonce, claim } = startFlow();
    const { jar, claim_link } = browser(nonce);
    claim_link.mockRejectedValue(new Error("upstream down"));

    const rejection = await confirmDiscordLink(claim).catch((err: unknown) => err);

    expect(isHttpError(rejection, 500)).toBe(true);
    expect(jar.has(DISCORD_LINK_COOKIE)).toBe(true);
  });
});

describe("finalizing a Discord sign-in through Nocturne Relay", () => {
  function relayFlow(purpose: "link" | "install" = "link", subjectId = "member-a") {
    const { state, nonce } = signRelayDiscordState(purpose, "sleepy", subjectId);
    return { state, nonce, claim: "relay-claim" };
  }

  it("names the account, having the API read the claim without keeping it", async () => {
    const { state, nonce, claim } = relayFlow();
    browser(nonce);

    await expect(getRelayDiscordClaim({ claim, state })).resolves.toEqual({
      purpose: "link",
      discordUsername: "dana",
    });
    expect(read_relay_claim).toHaveBeenCalledExactlyOnceWith({ claim, state, keep: false });
  });

  it("links the account on confirmation, keeping the claim as the relay's proof", async () => {
    const { state, nonce, claim } = relayFlow();
    const { jar, claim_link } = browser(nonce);

    await expect(confirmRelayDiscordLink({ claim, state })).resolves.toEqual({
      label: "sleepy",
      displayName: "Sleepy",
    });

    expect(read_relay_claim).toHaveBeenCalledExactlyOnceWith({ claim, state, keep: true });
    expect(create_pending).toHaveBeenCalledExactlyOnceWith(
      "discord",
      "123456789012345678",
      "dana",
      "sleepy",
      "oauth2-finalize"
    );
    expect(claim_link).toHaveBeenCalledExactlyOnceWith({ token: "pending-token" });
    expect(jar.has(DISCORD_LINK_COOKIE)).toBe(false);
  });

  it("names the server the relay added the bot to", async () => {
    const { state, nonce, claim } = relayFlow("install");
    read_relay_claim.mockResolvedValue({ purpose: "install", guildId: "1300000000000000001" });
    browser(nonce);

    await expect(getRelayDiscordClaim({ claim, state })).resolves.toEqual({
      purpose: "install",
      guildId: "1300000000000000001",
    });
  });

  it("links nothing from an install claim", async () => {
    const { state, nonce, claim } = relayFlow("install");
    read_relay_claim.mockResolvedValue({ purpose: "install", guildId: "1300000000000000001" });
    const { claim_link } = browser(nonce);

    await expect(rejectionStatus(() => confirmRelayDiscordLink({ claim, state }))).resolves.toBe(
      400
    );
    expect(claim_link).not.toHaveBeenCalled();
  });

  it("links nothing when the claim is for another purpose than the state", async () => {
    const { state, nonce, claim } = relayFlow("install");
    const { claim_link } = browser(nonce);

    await expect(getRelayDiscordClaim({ claim, state })).resolves.toBeNull();
    await expect(rejectionStatus(() => confirmRelayDiscordLink({ claim, state }))).resolves.toBe(
      400
    );
    expect(claim_link).not.toHaveBeenCalled();
  });

  it.each([
    ["another browser", (nonce: string) => browser(`${nonce}-other`)],
    ["another member", (nonce: string) => browser(nonce, "member-b")],
    ["no link cookie", () => browser(undefined)],
  ])("asks the API nothing for %s", async (_label, open) => {
    const { state, nonce, claim } = relayFlow();
    const { claim_link } = open(nonce);

    await expect(getRelayDiscordClaim({ claim, state })).resolves.toBeNull();
    await expect(rejectionStatus(() => confirmRelayDiscordLink({ claim, state }))).resolves.toBe(
      400
    );
    expect(read_relay_claim).not.toHaveBeenCalled();
    expect(claim_link).not.toHaveBeenCalled();
  });

  it("links nothing when the API finds the claim not valid", async () => {
    const { state, nonce, claim } = relayFlow();
    read_relay_claim.mockRejectedValue({ status: 400, code: "relay_discord_invalid_claim" });
    const { claim_link } = browser(nonce);

    await expect(getRelayDiscordClaim({ claim, state })).resolves.toBeNull();
    await expect(rejectionStatus(() => confirmRelayDiscordLink({ claim, state }))).resolves.toBe(
      400
    );
    expect(claim_link).not.toHaveBeenCalled();
  });
});
