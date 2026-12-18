import type { RequestHandler } from "./$types";
import { RelayDiscordAdapter, parseRelayInbound, runWithContext } from "@nocturne/bot";
import { getBot } from "#lib/server/bot/index.js";
import { buildScopedBotApiClient, buildUnscopedBotApiClient } from "#lib/server/bot/api-client.js";
import { isTrustedInstanceRequest } from "#lib/server/instance-key.js";

const json = (status: number, error: string) =>
  new Response(JSON.stringify({ error }), {
    status,
    headers: { "Content-Type": "application/json" },
  });

/**
 * A Discord command or button press that Nocturne Relay routed to this instance, forwarded by the
 * API that holds the relay socket. Only the instance key may call it: the bot answers with
 * instance-key privilege. The relay has already deferred the interaction, so the work runs after
 * the answer, and its replies go back through the relay.
 */
export const POST: RequestHandler = async ({ request }) => {
  if (!isTrustedInstanceRequest(request)) {
    return new Response(null, { status: 401 });
  }

  let body: unknown;
  try {
    body = await request.json();
  } catch {
    return json(400, "invalid_inbound");
  }
  const inbound = parseRelayInbound(body);
  if (!inbound) return json(400, "invalid_inbound");

  let bot: Awaited<ReturnType<typeof getBot>>;
  try {
    bot = await getBot();
  } catch {
    return json(503, "bot_starting");
  }
  const adapter = bot.getAdapter("discord");
  if (!(adapter instanceof RelayDiscordAdapter)) {
    return json(409, "discord_not_relayed");
  }

  // The tenant is resolved by requireLink from the chat identity, never from a forwarded host:
  // this request comes from the API, not from the tenant the person uses. Global fetch: see
  // buildBotApiClient.
  const context = {
    unscopedApi: buildUnscopedBotApiClient(fetch, { "X-Forwarded-Proto": "https" }),
    scopedApiFactory: (tenantSlug: string) => buildScopedBotApiClient(fetch, tenantSlug),
    resolvedTenantSlug: null,
    resolvedLink: null,
  };
  runWithContext(context, () => adapter.handleInbound(inbound));
  return new Response(null, { status: 202 });
};
