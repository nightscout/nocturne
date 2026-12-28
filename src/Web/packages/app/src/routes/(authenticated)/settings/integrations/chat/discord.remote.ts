/**
 * Remote functions for the Discord section of the chat accounts page.
 *
 * Only contains server-side logic that needs process.env or crypto. For CRUD operations on chat
 * identity links, use #lib/api/generated/chatIdentities.generated.remote.ts.
 */
import { getRequestEvent, query, command } from "$app/server";
import { z } from "zod";
import {
  DISCORD_LINK_COOKIE,
  DISCORD_LINK_LIFETIME_MS,
  RELAY_DISCORD_LIFETIME_MS,
  signDiscordLinkState,
  signRelayDiscordState,
} from "#lib/server/bot/oauth-state.js";
import { getDiscordOAuthConfig } from "#lib/server/bot/platform-credentials.js";
import { extractTenantSlug, getOriginalHost } from "#lib/server/request-host.js";
import { errorStatus } from "#lib/forms/submit-error.js";
import { discordNotSetUp, instanceNotFound } from "#lib/api/sign-in-messages.svelte.js";
import { parseCode, parseErrorBody } from "#lib/api/error-body.js";

/**
 * Discord through Nocturne Relay, offered when this instance has no Discord application of its own:
 * the code to type after `/connect`, whether this member may add the bot to a server, and which of
 * the member's Discord accounts the relay has no link for (empty when not known). `withdrawn` when
 * the relay offered Discord and no longer does. Null when the relay never offered Discord, or the
 * API could not say.
 */
async function relayDiscord() {
  const { locals } = getRequestEvent();
  try {
    const status = await locals.apiClient.relayDiscord.getRelayDiscordStatus();
    if (status.offered) {
      return {
        withdrawn: false,
        connectCode: status.connectCode ?? null,
        canAddBot: locals.isPlatformAdmin,
        unheldUserIds: status.unheldUserIds ?? [],
      };
    }
    return status.withdrawn
      ? { withdrawn: true, connectCode: null, canAddBot: false, unheldUserIds: [] }
      : null;
  } catch {
    return null;
  }
}

/**
 * Get Discord integration configuration. Credentials resolve from the admin-UI platform settings
 * first, then the environment (see getDiscordOAuthConfig).
 */
export const getDiscordConfig = query(async () => {
  const { request, fetch } = getRequestEvent();

  const { applicationId, clientSecret } = await getDiscordOAuthConfig(fetch);
  const baseDomain = process.env.BASE_DOMAIN ?? null;
  const isOauthConfigured = !!applicationId && !!clientSecret;

  return {
    discordApplicationId: applicationId,
    isOauthConfigured,
    relay: isOauthConfigured || applicationId ? null : await relayDiscord(),
    baseDomain,
    currentHost: getOriginalHost(request),
  };
});

/** Starts the Discord OAuth2 link flow for the signed-in member; see {@link signDiscordLinkState}. */
export const initiateDiscordLink = command(async () => {
  const { url, fetch, locals, cookies } = getRequestEvent();
  const subjectId = locals.isAuthenticated ? locals.user?.subjectId : undefined;
  if (!subjectId) return locals.answerUnauthorizedCommand();

  const { applicationId: clientId } = await getDiscordOAuthConfig(fetch);
  const baseDomain = process.env.BASE_DOMAIN;
  if (!clientId || !baseDomain) {
    return { error: discordNotSetUp() };
  }

  const slug = extractTenantSlug(url.host, baseDomain);
  if (!slug) {
    return { error: instanceNotFound() };
  }

  const { state, nonce } = signDiscordLinkState(slug, subjectId);
  cookies.set(DISCORD_LINK_COOKIE, nonce, {
    path: "/",
    httpOnly: true,
    sameSite: "lax",
    maxAge: DISCORD_LINK_LIFETIME_MS / 1000,
  });
  const redirectUri = `https://${baseDomain}/auth/bot/discord/callback`;
  const authorizeUrl = new URL("https://discord.com/api/oauth2/authorize");
  authorizeUrl.searchParams.set("client_id", clientId);
  authorizeUrl.searchParams.set("redirect_uri", redirectUri);
  authorizeUrl.searchParams.set("response_type", "code");
  authorizeUrl.searchParams.set("scope", "identify");
  authorizeUrl.searchParams.set("state", state);
  authorizeUrl.searchParams.set("prompt", "none");

  return { redirectUrl: authorizeUrl.toString() };
});

/**
 * The problem code of an API refusal: NSwag throws the parsed problem for a status the operation
 * declares, and leaves the body unparsed for any other.
 */
function problemCode(err: unknown): string | undefined {
  const declared =
    err && typeof err === "object" && "code" in err ? parseCode(err.code) : undefined;
  return declared ?? parseErrorBody(err)?.code;
}

/** Why the relay did not start a Discord sign-in; the page names each to the member. */
export type RelayDiscordRefusal =
  | "not_offered"
  | "plan_ended"
  | "link_limit_reached"
  | "server_limit_reached"
  | "forbidden"
  | "busy"
  | "unreachable"
  | "no_tenant";

const RELAY_REFUSALS: Record<string, RelayDiscordRefusal> = {
  relay_discord_not_offered: "not_offered",
  relay_discord_plan_ended: "plan_ended",
  relay_discord_forbidden: "forbidden",
  relay_rate_limited: "busy",
};

/**
 * The relay's limit for a link is the number of linked people; for an install, the number of
 * servers.
 */
const LIMIT_REFUSALS: Record<"link" | "install", RelayDiscordRefusal> = {
  link: "link_limit_reached",
  install: "server_limit_reached",
};

/**
 * Starts a Discord sign-in through Nocturne Relay: to link the member's Discord account, or, for a
 * platform admin, to add the bot to a Discord server. The relay returns the member to the finalize
 * page of this tenant with the state signed here; see {@link signRelayDiscordState}.
 */
export const initiateRelayDiscord = command(
  z.enum(["link", "install"]),
  async (purpose): Promise<{ redirectUrl: string } | { refused: RelayDiscordRefusal }> => {
    const { url, locals, cookies } = getRequestEvent();
    const subjectId = locals.isAuthenticated ? locals.user?.subjectId : undefined;
    if (!subjectId) return locals.answerUnauthorizedCommand();

    const baseDomain = process.env.BASE_DOMAIN;
    const slug = baseDomain ? extractTenantSlug(url.host, baseDomain) : null;
    if (!baseDomain || !slug) return { refused: "no_tenant" };

    const { state, nonce } = signRelayDiscordState(purpose, slug, subjectId);
    try {
      const { url: redirectUrl } = await locals.apiClient.relayDiscord.authorizeRelayDiscord({
        purpose,
        returnTo: `https://${slug}.${baseDomain}/auth/bot/discord/finalize`,
        state,
      });
      if (!redirectUrl) return { refused: "unreachable" };
      cookies.set(DISCORD_LINK_COOKIE, nonce, {
        path: "/",
        httpOnly: true,
        sameSite: "lax",
        maxAge: RELAY_DISCORD_LIFETIME_MS / 1000,
      });
      return { redirectUrl };
    } catch (err) {
      const code = problemCode(err);
      const refusal =
        code === "relay_discord_limit_reached"
          ? LIMIT_REFUSALS[purpose]
          : RELAY_REFUSALS[code ?? ""];
      if (refusal) return { refused: refusal };
      if (errorStatus(err) === 401) throw err;
      return { refused: "unreachable" };
    }
  }
);
