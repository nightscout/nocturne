import { buildScopedBotApiClient } from "#lib/server/bot/api-client.js";
import { isTrustedInstanceRequest } from "#lib/server/instance-key.js";
import type { BotApiClient } from "@nocturne/bot";

const refused = (error: string, status: number) => Response.json({ error }, { status });

/**
 * Takes a delivery the API hands to the bot: checks the caller, reads the body with `parse` and
 * starts `send` in the background, which reports its own outcome. Answers 202 once it has started.
 *
 * The routes that use it are public HTTP endpoints: the gateway routes /api/** here and
 * hooks.server.ts keeps /api/v4/bot out of the credential-scoping proxy and the status probe
 * (isWebAppApiPath). A delivery posts to a chat platform and writes delivery state with
 * instance-key (admin) privilege, so the caller must present the instance key before anything else
 * happens.
 */
export async function takeInstanceDispatch<T extends { tenantSlug: string }>(
  request: Request,
  parse: (body: unknown) => T | undefined,
  send: (event: T, api: BotApiClient) => Promise<void>
): Promise<Response> {
  if (!isTrustedInstanceRequest(request)) {
    return new Response(null, { status: 401 });
  }

  try {
    const event = parse(await request.json());
    if (!event) return refused("Invalid alert dispatch", 400);

    // The target tenant comes from the authenticated body, not from
    // X-Forwarded-Host: the edge gateway does not sanitize that header, so a
    // forwarded host lets the caller choose which tenant the admin-privileged
    // API calls land on. buildScopedBotApiClient derives the host from the
    // server's BASE_DOMAIN and this slug.
    // Shape-checked, not just present. The slug becomes a label in the Host header
    // buildScopedBotApiClient constructs, so a value containing a dot resolves as a
    // different host than intended — `<token>.share` would put the API into
    // share-resolution mode. Anything else non-conforming would reach undici and
    // throw, surfacing as a 500 rather than a bad request.
    if (!/^[a-z0-9][a-z0-9-]*$/.test(event.tenantSlug)) {
      return refused("tenantSlug is required", 400);
    }

    // Global fetch: see buildBotApiClient.
    void send(event, buildScopedBotApiClient(fetch, event.tenantSlug));
    return new Response(null, { status: 202 });
  } catch (err) {
    console.error("Bot dispatch failed:", err);
    return refused("Dispatch failed", 500);
  }
}
