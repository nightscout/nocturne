import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { errorStatus } from "#lib/forms/submit-error.js";
import {
  DISCORD_LINK_COOKIE,
  verifyDiscordLinkState,
  verifyRelayDiscordState,
} from "#lib/server/bot/oauth-state.js";
import { signInLocals } from "#lib/test-utils/sign-in-locals.js";

let event: Record<string, unknown>;

vi.mock("$app/server", () => ({
  getRequestEvent: () => event,
  query: (...args: unknown[]) => args.at(-1),
  command: (...args: unknown[]) => args.at(-1),
}));

const held = vi.hoisted(() => ({
  oauth: { applicationId: "000000000000000000", clientSecret: "secret" } as {
    applicationId: string | null;
    clientSecret: string | null;
  },
}));

vi.mock("#lib/server/bot/platform-credentials.js", () => ({
  getDiscordOAuthConfig: async () => held.oauth,
}));

const { getDiscordConfig, initiateDiscordLink, initiateRelayDiscord } =
  await import("./discord.remote");

const relayDiscord = {
  getRelayDiscordStatus: vi.fn(),
  authorizeRelayDiscord: vi.fn(),
};

function request(locals: Record<string, unknown>) {
  const set = vi.fn();
  event = {
    url: new URL("https://sleepy.nocturne.test/settings/integrations/discord"),
    request: new Request("https://sleepy.nocturne.test/settings/integrations/discord"),
    locals: {
      ...signInLocals(false, "/settings/integrations/discord"),
      apiClient: { relayDiscord },
      isPlatformAdmin: false,
      ...locals,
    },
    cookies: { set },
    fetch,
  };
  return set;
}

beforeEach(() => {
  vi.stubEnv("INSTANCE_KEY", "a-test-instance-key-of-length");
  vi.stubEnv("BASE_DOMAIN", "nocturne.test");
});

afterEach(() => {
  vi.unstubAllEnvs();
  held.oauth = { applicationId: "000000000000000000", clientSecret: "secret" };
  relayDiscord.getRelayDiscordStatus.mockReset();
  relayDiscord.authorizeRelayDiscord.mockReset();
});

describe("initiateDiscordLink", () => {
  it("refuses a visitor who is not signed in", async () => {
    const set_cookie = request({ isAuthenticated: false, user: null });

    await expect(
      initiateDiscordLink().then(
        () => undefined,
        (rejection: unknown) => errorStatus(rejection)
      )
    ).resolves.toBe(401);
    expect(set_cookie).not.toHaveBeenCalled();
  });

  it("binds the state to the signed-in member and to this browser's link cookie", async () => {
    const set_cookie = request({ isAuthenticated: true, user: { subjectId: "member-a" } });

    const result = await initiateDiscordLink();
    const state = new URL((result as { redirectUrl: string }).redirectUrl).searchParams.get(
      "state"
    )!;
    const payload = verifyDiscordLinkState(state);

    expect(payload).toMatchObject({ slug: "sleepy", subjectId: "member-a" });
    expect(set_cookie).toHaveBeenCalledExactlyOnceWith(
      DISCORD_LINK_COOKIE,
      payload!.nonce,
      expect.objectContaining({ httpOnly: true, sameSite: "lax", path: "/" })
    );
  });
});

describe("getDiscordConfig and Nocturne Relay", () => {
  const signedIn = { isAuthenticated: true, user: { subjectId: "member-a" } };

  it("offers the relay with its connect code when this server has no Discord application", async () => {
    held.oauth = { applicationId: null, clientSecret: null };
    relayDiscord.getRelayDiscordStatus.mockResolvedValue({
      offered: true,
      connectCode: "K7Q2.M9XD",
    });
    request(signedIn);

    expect((await getDiscordConfig()).relay).toEqual({
      withdrawn: false,
      connectCode: "K7Q2.M9XD",
      canAddBot: false,
      unheldUserIds: [],
    });
  });

  it("names the member's Discord accounts the relay has no link for", async () => {
    held.oauth = { applicationId: null, clientSecret: null };
    relayDiscord.getRelayDiscordStatus.mockResolvedValue({
      offered: true,
      connectCode: "K7Q2.M9XD",
      unheldUserIds: ["222222222222222222"],
    });
    request(signedIn);

    expect((await getDiscordConfig()).relay?.unheldUserIds).toEqual(["222222222222222222"]);
  });

  it("says when the relay no longer offers Discord, with nothing to link or add", async () => {
    held.oauth = { applicationId: null, clientSecret: null };
    relayDiscord.getRelayDiscordStatus.mockResolvedValue({ offered: false, withdrawn: true });
    request({ ...signedIn, isPlatformAdmin: true });

    expect((await getDiscordConfig()).relay).toEqual({
      withdrawn: true,
      connectCode: null,
      canAddBot: false,
      unheldUserIds: [],
    });
  });

  it("lets only a platform admin add the bot to a server", async () => {
    held.oauth = { applicationId: null, clientSecret: null };
    relayDiscord.getRelayDiscordStatus.mockResolvedValue({
      offered: true,
      connectCode: "K7Q2.M9XD",
    });
    request({ ...signedIn, isPlatformAdmin: true });

    expect((await getDiscordConfig()).relay?.canAddBot).toBe(true);
  });

  it("does not ask the relay when this server has its own Discord application", async () => {
    request(signedIn);

    expect((await getDiscordConfig()).relay).toBeNull();
    expect(relayDiscord.getRelayDiscordStatus).not.toHaveBeenCalled();
  });

  it.each([
    [
      "the relay offers no Discord",
      () => relayDiscord.getRelayDiscordStatus.mockResolvedValue({ offered: false }),
    ],
    [
      "the API cannot say",
      () => relayDiscord.getRelayDiscordStatus.mockRejectedValue(new Error("down")),
    ],
  ])("offers nothing when %s", async (_label, arrange) => {
    held.oauth = { applicationId: null, clientSecret: null };
    arrange();
    request(signedIn);

    expect((await getDiscordConfig()).relay).toBeNull();
  });
});

describe("initiateRelayDiscord", () => {
  const signedIn = { isAuthenticated: true, user: { subjectId: "member-a" } };

  it("refuses a visitor who is not signed in", async () => {
    request({ isAuthenticated: false, user: null });

    await expect(
      initiateRelayDiscord("link").then(
        () => undefined,
        (rejection: unknown) => errorStatus(rejection)
      )
    ).resolves.toBe(401);
    expect(relayDiscord.authorizeRelayDiscord).not.toHaveBeenCalled();
  });

  it.each(["link", "install"] as const)(
    "asks for the relay's address to %s, returning to this tenant with a state bound to the member and browser",
    async (purpose) => {
      relayDiscord.authorizeRelayDiscord.mockResolvedValue({
        url: "https://discord.com/oauth2/authorize?x=1",
      });
      const setCookie = request(signedIn);

      const result = await initiateRelayDiscord(purpose);

      expect(result).toEqual({ redirectUrl: "https://discord.com/oauth2/authorize?x=1" });
      const body = relayDiscord.authorizeRelayDiscord.mock.calls[0][0];
      expect(body).toMatchObject({
        purpose,
        returnTo: "https://sleepy.nocturne.test/auth/bot/discord/finalize",
      });
      expect(body.state.length).toBeLessThanOrEqual(128);
      const nonce = setCookie.mock.calls[0][1];
      expect(setCookie).toHaveBeenCalledExactlyOnceWith(
        DISCORD_LINK_COOKIE,
        nonce,
        expect.objectContaining({ httpOnly: true, sameSite: "lax", path: "/" })
      );
      expect(
        verifyRelayDiscordState(body.state, { slug: "sleepy", subjectId: "member-a", nonce })
      ).toBe(purpose);
    }
  );

  it.each([
    ["link", "relay_discord_limit_reached", "link_limit_reached"],
    ["install", "relay_discord_limit_reached", "server_limit_reached"],
  ] as const)("names the limit a %s reached", async (purpose, code, refused) => {
    relayDiscord.authorizeRelayDiscord.mockRejectedValue({ status: 409, code });
    request(signedIn);

    expect(await initiateRelayDiscord(purpose)).toEqual({ refused });
  });

  it.each([
    ["relay_discord_plan_ended", "plan_ended"],
    ["relay_discord_forbidden", "forbidden"],
    ["relay_discord_not_offered", "not_offered"],
  ])("names the refusal %s and sets no cookie", async (code, refused) => {
    relayDiscord.authorizeRelayDiscord.mockRejectedValue({ status: 409, code });
    const setCookie = request(signedIn);

    const result = await initiateRelayDiscord("link");

    expect(result).toEqual({ refused });
    expect(setCookie).not.toHaveBeenCalled();
  });

  it("reads a refusal on a status the API does not declare from the raw body", async () => {
    relayDiscord.authorizeRelayDiscord.mockRejectedValue({
      status: 429,
      response: JSON.stringify({ code: "relay_rate_limited" }),
    });
    request(signedIn);

    expect(await initiateRelayDiscord("link")).toEqual({ refused: "busy" });
  });

  it("says the relay could not be reached when the API fails otherwise", async () => {
    relayDiscord.authorizeRelayDiscord.mockRejectedValue(new Error("connect ECONNREFUSED"));
    request(signedIn);

    expect(await initiateRelayDiscord("link")).toEqual({ refused: "unreachable" });
  });
});
