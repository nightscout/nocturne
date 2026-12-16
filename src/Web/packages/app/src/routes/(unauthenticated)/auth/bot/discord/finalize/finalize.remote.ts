import { command, getRequestEvent, query } from "$app/server";
import { error } from "@sveltejs/kit";
import { z } from "zod";
import { platformHandle } from "@nocturne/bot";
import { buildScopedBotApiClient } from "#lib/server/bot/api-client.js";
import {
  DISCORD_LINK_COOKIE,
  verifyDiscordLinkClaim,
  verifyRelayDiscordState,
  type DiscordLinkBinding,
  type DiscordLinkClaim,
} from "#lib/server/bot/oauth-state.js";
import { extractTenantSlug, getOriginalHost } from "#lib/server/request-host.js";
import { errorStatus } from "#lib/forms/submit-error.js";

const INVALID_CLAIM = "Invalid or expired Discord link claim.";

/** The member finalizing, on this tenant, in the browser holding the flow's cookie. */
function bindingForThisRequest(): DiscordLinkBinding | null {
  const { locals, request, cookies } = getRequestEvent();
  const subjectId = locals.isAuthenticated ? locals.user?.subjectId : undefined;
  const slug = extractTenantSlug(getOriginalHost(request), process.env.BASE_DOMAIN);
  const nonce = cookies.get(DISCORD_LINK_COOKIE);
  if (!subjectId || !slug || !nonce) return null;
  return { slug, subjectId, nonce };
}

function claimForThisRequest(claim: string): DiscordLinkClaim | null {
  const binding = bindingForThisRequest();
  return binding ? verifyDiscordLinkClaim(claim, binding) : null;
}

/** Links the Discord account to the member finalizing, as a pending link they claim at once. */
async function completeLink(slug: string, discordUserId: string, discordUsername: string | null) {
  const { locals, cookies, fetch } = getRequestEvent();
  const { token } = await buildScopedBotApiClient(fetch, slug).pendingLinks.create(
    "discord",
    discordUserId,
    discordUsername,
    slug,
    "oauth2-finalize"
  );
  if (!token) throw error(502, "Failed to issue claim token.");

  const link = await locals.apiClient.chatIdentity.claimLink({ token }).catch((err: unknown) => {
    const status = errorStatus(err);
    if (status === 400) throw error(400, INVALID_CLAIM);
    if (status === 409)
      throw error(409, "This Discord account is already linked to another member.");
    throw err;
  });
  cookies.delete(DISCORD_LINK_COOKIE, { path: "/" });
  return { label: link.label ?? "", displayName: link.displayName ?? "" };
}

/**
 * The Discord account the finalize page asks the member to confirm, or null when the claim is not
 * theirs to redeem here.
 */
export const getDiscordLinkClaim = query(z.string(), async (claim) => {
  const payload = claimForThisRequest(claim);
  return payload ? { discordUsername: payload.discordUsername } : null;
});

export const confirmDiscordLink = command(z.string(), async (claim) => {
  const payload = claimForThisRequest(claim);
  if (!payload) throw error(400, INVALID_CLAIM);
  return completeLink(payload.slug, payload.discordUserId, payload.discordUsername);
});

const RelayClaimInput = z.object({ claim: z.string(), state: z.string() });

/**
 * The claim Nocturne Relay returned with the member, read by the API, when the state it came back
 * with was signed for this member, browser and tenant, and the claim is for the same purpose. With
 * `keep`, the API keeps a link claim as the proof the relay needs to route that Discord user here.
 */
async function readRelayClaim({ claim, state }: z.infer<typeof RelayClaimInput>, keep: boolean) {
  const binding = bindingForThisRequest();
  const purpose = binding ? verifyRelayDiscordState(state, binding) : null;
  if (!binding || !purpose) return null;

  const { locals } = getRequestEvent();
  try {
    const read = await locals.apiClient.relayDiscord.readRelayDiscordClaim({ claim, state, keep });
    return read.purpose === purpose ? { slug: binding.slug, read } : null;
  } catch (err) {
    if (errorStatus(err) === 400) return null;
    throw err;
  }
}

/**
 * What a relayed Discord sign-in did: the account the finalize page asks the member to confirm, or
 * the server the relay added the bot to. Null when it is not theirs to finish here.
 */
export const getRelayDiscordClaim = query(RelayClaimInput, async (input) => {
  const result = await readRelayClaim(input, false);
  if (!result) return null;
  return result.read.purpose === "install"
    ? { purpose: "install" as const, guildId: result.read.guildId ?? null }
    : {
        purpose: "link" as const,
        discordUsername: platformHandle("discord", result.read.username),
      };
});

export const confirmRelayDiscordLink = command(RelayClaimInput, async (input) => {
  const result = await readRelayClaim(input, true);
  const userId = result?.read.purpose === "link" ? result.read.userId : undefined;
  if (!result || !userId) throw error(400, INVALID_CLAIM);
  return completeLink(result.slug, userId, platformHandle("discord", result.read.username));
});
