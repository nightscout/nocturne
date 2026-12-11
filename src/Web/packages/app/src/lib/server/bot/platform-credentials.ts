import { DISCORD_APPLICATION_ID, DISCORD_CLIENT_SECRET } from "$app/env/private";
import type { PlatformCredentials } from "#lib/api/index.js";
import { createServerApiClient, getApiBaseUrl } from "#lib/server/api-client-factory.js";
import { getHashedInstanceKey } from "#lib/server/instance-key.js";

/**
 * Fetches all decrypted platform credentials over the instance-key (server-to-server) endpoint.
 * Returns null only when no API is configured, and the caller then uses the environment. Throws
 * when the API call fails or answers nothing, since a bot built from the environment alone would
 * run without the platforms the stored settings enable.
 */
export async function fetchDecryptedPlatformCredentials(
  fetchFn: typeof fetch
): Promise<PlatformCredentials[] | null> {
  const apiBaseUrl = getApiBaseUrl();
  if (!apiBaseUrl) return null;
  const client = createServerApiClient(apiBaseUrl, fetchFn, {
    hashedInstanceKey: getHashedInstanceKey(),
    extraHeaders: { "X-Forwarded-Proto": "https" },
  });
  const stored = await client.platformSettings.getAllDecrypted();
  if (!stored) throw new Error("The API answered with no platform settings");
  return stored;
}

export interface DiscordOAuthConfig {
  /** OAuth2 client id — the Discord Application ID, shared with the bot adapter. */
  applicationId: string | null;
  /** OAuth2 client secret. Null disables the in-app Link-Discord flow. */
  clientSecret: string | null;
}

/**
 * Resolves the Discord OAuth2 credentials for the account-linking flow.
 *
 * Mirrors the bot adapter's precedence: a Discord platform-settings entry owns the category, so
 * when one exists its values win over environment variables (and a disabled entry turns OAuth off
 * regardless of env). With no database entry, DISCORD_APPLICATION_ID / DISCORD_CLIENT_SECRET are
 * used. When an API is configured and cannot be read, the stored entry is unknown, so the
 * environment's credentials are not used: OAuth is unavailable for the request.
 */
export async function getDiscordOAuthConfig(fetchFn: typeof fetch): Promise<DiscordOAuthConfig> {
  let all: PlatformCredentials[] | null;
  try {
    all = await fetchDecryptedPlatformCredentials(fetchFn);
  } catch (err) {
    console.warn(
      "[platform-credentials] Discord OAuth is unavailable: the platform settings could not be read:",
      err
    );
    return { applicationId: null, clientSecret: null };
  }
  const discord = all?.find((c) => c.category === "discord");
  if (discord) {
    if (!discord.enabled) return { applicationId: null, clientSecret: null };
    return {
      applicationId: discord.fields?.["applicationId"] || null,
      clientSecret: discord.fields?.["clientSecret"] || null,
    };
  }
  return {
    applicationId: DISCORD_APPLICATION_ID || null,
    clientSecret: DISCORD_CLIENT_SECRET || null,
  };
}
