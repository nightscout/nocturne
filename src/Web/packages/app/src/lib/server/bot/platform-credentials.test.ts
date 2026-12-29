import { beforeEach, describe, expect, it, vi } from "vitest";

const held = vi.hoisted(() => ({
  apiBaseUrl: null as string | null,
  getAllDecrypted: undefined as unknown as () => Promise<unknown>,
}));

vi.mock("$app/env/private", () => ({
  ForwardedHeaders__ForwardLimit: undefined,
  ForwardedHeaders__KnownNetworks: undefined,
  ForwardedHeaders__KnownProxies: undefined,
  DISCORD_APPLICATION_ID: "env-application-id",
  DISCORD_CLIENT_SECRET: "env-client-secret",
}));
vi.mock("#lib/server/api-client-factory.js", () => ({
  getApiBaseUrl: () => held.apiBaseUrl,
  createServerApiClient: () => ({
    platformSettings: { getAllDecrypted: () => held.getAllDecrypted() },
  }),
}));
vi.mock("#lib/server/instance-key.js", () => ({ getHashedInstanceKey: () => "hashed" }));

const { fetchDecryptedPlatformCredentials, getDiscordOAuthConfig } =
  await import("./platform-credentials");

const ENV_CONFIG = { applicationId: "env-application-id", clientSecret: "env-client-secret" };
const UNAVAILABLE = { applicationId: null, clientSecret: null };

beforeEach(() => {
  held.apiBaseUrl = null;
  held.getAllDecrypted = vi.fn(async () => []);
  vi.spyOn(console, "warn").mockImplementation(() => {});
});

describe("fetchDecryptedPlatformCredentials", () => {
  it("answers null, without calling anything, when no API is configured", async () => {
    await expect(fetchDecryptedPlatformCredentials(fetch)).resolves.toBeNull();
    expect(held.getAllDecrypted).not.toHaveBeenCalled();
  });

  it("answers the stored credentials, an empty list included, when the API answers", async () => {
    held.apiBaseUrl = "http://api.test";
    const stored = [{ category: "discord", enabled: true, fields: {} }];
    held.getAllDecrypted = async () => stored;
    await expect(fetchDecryptedPlatformCredentials(fetch)).resolves.toBe(stored);

    held.getAllDecrypted = async () => [];
    await expect(fetchDecryptedPlatformCredentials(fetch)).resolves.toEqual([]);
  });

  it("rejects, rather than answer null, when the API call fails", async () => {
    held.apiBaseUrl = "http://api.test";
    held.getAllDecrypted = async () => {
      throw new Error("connect ECONNREFUSED");
    };

    await expect(fetchDecryptedPlatformCredentials(fetch)).rejects.toThrow("connect ECONNREFUSED");
  });

  it("rejects when the API answers with nothing", async () => {
    held.apiBaseUrl = "http://api.test";
    held.getAllDecrypted = async () => undefined;

    await expect(fetchDecryptedPlatformCredentials(fetch)).rejects.toThrow();
  });
});

describe("getDiscordOAuthConfig", () => {
  it("uses the environment's credentials when no API is configured", async () => {
    await expect(getDiscordOAuthConfig(fetch)).resolves.toEqual(ENV_CONFIG);
  });

  it("uses the environment's credentials when the API holds no Discord entry", async () => {
    held.apiBaseUrl = "http://api.test";
    held.getAllDecrypted = async () => [{ category: "telegram", enabled: true, fields: {} }];

    await expect(getDiscordOAuthConfig(fetch)).resolves.toEqual(ENV_CONFIG);
  });

  it("uses the stored entry over the environment", async () => {
    held.apiBaseUrl = "http://api.test";
    held.getAllDecrypted = async () => [
      {
        category: "discord",
        enabled: true,
        fields: { applicationId: "stored-id", clientSecret: "stored-secret" },
      },
    ];

    await expect(getDiscordOAuthConfig(fetch)).resolves.toEqual({
      applicationId: "stored-id",
      clientSecret: "stored-secret",
    });
  });

  it("is unavailable when the stored entry is disabled, whatever the environment holds", async () => {
    held.apiBaseUrl = "http://api.test";
    held.getAllDecrypted = async () => [{ category: "discord", enabled: false, fields: {} }];

    await expect(getDiscordOAuthConfig(fetch)).resolves.toEqual(UNAVAILABLE);
  });

  it("is unavailable, and logs, when the API is configured and the call fails: the environment's credentials are not used", async () => {
    held.apiBaseUrl = "http://api.test";
    held.getAllDecrypted = async () => {
      throw new Error("connect ECONNREFUSED");
    };

    await expect(getDiscordOAuthConfig(fetch)).resolves.toEqual(UNAVAILABLE);
    expect(console.warn).toHaveBeenCalledOnce();
  });
});
