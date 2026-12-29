import {
  createBot,
  registerAllCommands,
  resolvePlatforms,
  platformsFailedToInitialize,
  runningPlatforms,
  relayedPlatforms,
  AlertDeliveryHandler,
  errorMessage,
  fitFailureError,
  reportOutcome,
  unsentFailureOf,
  type BotOptions,
  type RelayChatConnection,
} from "@nocturne/bot";
import type {
  BotApiClient,
  ChatAlertDispatch,
  ChatRelayNoticeDispatch,
  OutcomeReport,
} from "@nocturne/bot";
import { createServerApiClient, getApiBaseUrl } from "#lib/server/api-client-factory.js";
import { getHashedInstanceKey } from "#lib/server/instance-key.js";
import { fetchDecryptedPlatformCredentials } from "./platform-credentials";
import { trackDelivery } from "./in-flight-deliveries";
import { botPostgresUrl } from "./state-url";

type Bot = ReturnType<typeof createBot>;

/** How long a request, or a dispatch running in the background, waits for the bot to start. */
export const BOT_WAIT_MS = 8_000;

const START_RETRY_FIRST_MS = 2_000;
const START_RETRY_MAX_MS = 60_000;
/**
 * Longer than a failed start's cap: each try initialises every adapter again, and a platform that
 * cannot start may never.
 */
const MISSING_PLATFORM_RETRY_MAX_MS = 15 * 60_000;
/**
 * Longer than a command's usual run and a background delivery's {@link BOT_WAIT_MS} wait plus a
 * slow send, so work that holds a replaced bot finishes.
 */
const REPLACED_BOT_GRACE_MS = 60_000;
const HEARTBEAT_MS = 60_000;

type InstanceClient = ReturnType<typeof createServerApiClient>;

let botInstance: Bot | null = null;
let started = false;
let startedFor: string | null = null;
let instanceClient: InstanceClient | null = null;
let heartbeatTimer: ReturnType<typeof setInterval> | null = null;
let replacingForRelay = false;
const ready = Promise.withResolvers<Bot>();
/**
 * What each bot followed of Nocturne Relay's offer: the Discord application it was offered, null
 * for none, or {@link SETTINGS_UNREAD} when the relay offered Discord but the stored settings could
 * not be read, so the relay went unused and the next heartbeat builds the bot again.
 */
const builtWithRelay = new WeakMap<Bot, string | null | typeof SETTINGS_UNREAD>();
const SETTINGS_UNREAD = Symbol("settings unread");

/**
 * Starts the bot, from the server's start-up and never from a request: the heartbeat timer and the
 * state's connection pool are created by the start, and must not belong to the first request's
 * async context. A start that fails is tried again, with a longer wait each time, from here. So is
 * a start that left out a platform whose adapter failed to initialise: the bot that runs more
 * platforms replaces the one running fewer, and the retries stop once every platform runs.
 */
export function startBot(): void {
  if (started) return;
  const baseDomain = process.env.BASE_DOMAIN;
  if (!baseDomain) {
    console.error(
      "[bot] BASE_DOMAIN is required for bot /connect link generation, so the bot is not started. " +
        "Set it via Aspire AppHost parameters or your .env file (e.g. localhost:1612 for dev)."
    );
    return;
  }
  started = true;
  startedFor = baseDomain;
  void attemptStart(baseDomain, START_RETRY_FIRST_MS);
}

async function attemptStart(baseDomain: string, retryInMs: number): Promise<void> {
  const retryLater = (maxMs: number) => {
    const waitMs = Math.min(retryInMs, maxMs);
    setTimeout(() => void attemptStart(baseDomain, waitMs * 2), waitMs);
    return waitMs;
  };

  let bot: Bot;
  try {
    bot = await initBot(baseDomain);
  } catch (err) {
    console.error(
      `[bot] could not start, trying again in ${retryLater(START_RETRY_MAX_MS) / 1000} s:`,
      err
    );
    return;
  }

  const previous = botInstance;
  const current =
    previous && runningPlatforms(bot).length <= runningPlatforms(previous).length ? previous : bot;
  if (current === bot) {
    botInstance = bot;
    ready.resolve(bot);
    startHeartbeat();
    reportRunning();
  }
  const unused = (retired: Bot) =>
    retired.shutdown().catch((err: unknown) => {
      console.warn("[bot] could not shut down a bot that is no longer used:", err);
    });
  if (current !== bot) await unused(bot);
  else if (previous) setTimeout(() => void unused(previous), REPLACED_BOT_GRACE_MS);

  const missing = platformsFailedToInitialize(current);
  if (missing.length > 0) {
    console.warn(
      `[bot] ${missing.join(", ")} did not start, trying again in ${retryLater(MISSING_PLATFORM_RETRY_MAX_MS) / 1000} s`
    );
  }
}

/** The started bot. Waits up to {@link BOT_WAIT_MS} for one that is still starting, then fails. */
export function getBot(): Promise<Bot> {
  if (botInstance) return Promise.resolve(botInstance);
  let timer: ReturnType<typeof setTimeout> | undefined;
  const timeout = new Promise<never>((_, reject) => {
    timer = setTimeout(() => reject(new Error("The bot is still starting")), BOT_WAIT_MS);
  });
  return Promise.race([ready.promise, timeout]).finally(() => clearTimeout(timer));
}

async function initBot(baseDomain: string): Promise<Bot> {
  const stored = await fetchDecryptedPlatformCredentials(fetch);
  const client = getInstanceClient();
  const relayApplicationId = client ? ((await readRelayOffer(client)) ?? null) : null;
  const options: BotOptions = {
    platforms: resolvePlatforms(
      stored,
      process.env,
      client && relayApplicationId ? { discord: relayConnection(client, relayApplicationId) } : {}
    ),
    postgresUrl: botPostgresUrl(),
  };

  const bot = createBot(options);
  builtWithRelay.set(
    bot,
    stored === null && relayApplicationId ? SETTINGS_UNREAD : relayApplicationId
  );
  registerAllCommands(bot, baseDomain);

  try {
    // An adapter holds no chat until the bot initialises, and a WhatsApp send without one skips
    // the stored route and goes to the number on the thread.
    await bot.initialize();
  } catch (err) {
    await bot.shutdown().catch(() => {});
    throw err;
  }

  return bot;
}

/** The API as the web app itself, by the instance key; null when no API is configured. */
function getInstanceClient(): InstanceClient | null {
  const apiBaseUrl = getApiBaseUrl();
  if (!apiBaseUrl) return null;
  instanceClient ??= createServerApiClient(apiBaseUrl, fetch, {
    hashedInstanceKey: getHashedInstanceKey(),
    extraHeaders: { "X-Forwarded-Proto": "https" },
  });
  return instanceClient;
}

/**
 * The Discord application Nocturne Relay offers this instance: null for none, undefined when the
 * API could not say. A bot built while the API cannot say runs no Discord through the relay, and
 * the next heartbeat asks again.
 */
async function readRelayOffer(client: InstanceClient): Promise<string | null | undefined> {
  try {
    return (await client.relayChat.getRelayChatDiscord()).applicationId ?? null;
  } catch (err) {
    console.warn("[bot] could not read what Nocturne Relay offers:", err);
    return undefined;
  }
}

/**
 * Discord through the relay, by way of the API. A send the API did not answer is a relay fault, so
 * the alert falls back to the next channel rather than wait for this one.
 */
function relayConnection(client: InstanceClient, applicationId: string): RelayChatConnection {
  return {
    applicationId,
    send: async (request) => {
      try {
        return await client.relayChat.sendRelayChatDiscord(request);
      } catch (err) {
        console.warn("[bot] a Discord send through Nocturne Relay did not reach the API:", err);
        return { ok: false, error: "api_unreachable", relayFault: true };
      }
    },
  };
}

/** Tells the API which platforms the current bot runs, an empty list included. */
function reportRunning(): void {
  const client = getInstanceClient();
  if (!botInstance || !client) return;
  const relayed = relayedPlatforms(botInstance);
  client.system
    .heartbeat({
      platforms: runningPlatforms(botInstance),
      relayPlatforms: relayed.length > 0 ? relayed : undefined,
      service: "bot",
    })
    .catch((err: unknown) => {
      console.warn("[bot] heartbeat failed:", err);
    });
  void followRelayOffer(client);
}

/**
 * Replaces the bot when what Nocturne Relay offers has changed since it was built: Discord through
 * the relay starts once the relay first offers it, and stops when the offer goes. Unlike a retry,
 * the new bot replaces the old one even when it runs fewer platforms.
 */
async function followRelayOffer(client: InstanceClient): Promise<void> {
  const current = botInstance;
  if (!current || !startedFor || replacingForRelay) return;
  replacingForRelay = true;
  try {
    const offer = await readRelayOffer(client);
    if (offer === undefined || offer === builtWithRelay.get(current)) return;

    const bot = await initBot(startedFor);
    const previous = botInstance;
    botInstance = bot;
    console.info(
      `[bot] Nocturne Relay ${offer ? "offers" : "no longer offers"} Discord; the bot restarted`
    );
    reportRunning();
    if (previous) {
      setTimeout(
        () =>
          void previous.shutdown().catch((err: unknown) => {
            console.warn("[bot] could not shut down a bot that is no longer used:", err);
          }),
        REPLACED_BOT_GRACE_MS
      );
    }
  } catch (err) {
    console.error("[bot] could not restart for what Nocturne Relay offers:", err);
  } finally {
    replacingForRelay = false;
  }
}

function startHeartbeat(): void {
  heartbeatTimer ??= setInterval(reportRunning, HEARTBEAT_MS);
}

/**
 * Delivers an alert and never rejects, so a caller may leave it running after it has answered the
 * API. {@link AlertDeliveryHandler.deliver} records its own outcome; a failure before it (the bot
 * not started, the handler not built) is recorded here as the delivery failing. The delivery is in
 * flight until then, which is what `drainDeliveries` waits for when the web app stops.
 */
export function handleBotDispatch(event: ChatAlertDispatch, api: BotApiClient): Promise<void> {
  return dispatch(event, api, (handler, onOutcome) => handler.deliver(event, onOutcome));
}

/** As {@link handleBotDispatch}, for a message about Nocturne Relay to a fallback channel. */
export function handleRelayNotice(
  event: ChatRelayNoticeDispatch,
  api: BotApiClient
): Promise<void> {
  return dispatch(event, api, (handler, onOutcome) => handler.deliverNotice(event, onOutcome));
}

function dispatch(
  event: { deliveryId: string },
  api: BotApiClient,
  send: (handler: AlertDeliveryHandler, onOutcome: (report: OutcomeReport) => void) => Promise<void>
): Promise<void> {
  return trackDelivery(event.deliveryId, api, async (onOutcome) => {
    try {
      const bot = await getBot();
      await send(new AlertDeliveryHandler(bot, api), onOutcome);
    } catch (err) {
      console.error(`[bot] delivery ${event.deliveryId} failed before it was sent:`, err);
      const report: OutcomeReport = () =>
        api.alerts.markFailed(event.deliveryId, {
          error: fitFailureError(errorMessage(err)),
          failure: unsentFailureOf(err),
        });
      onOutcome(report);
      await reportOutcome(report).catch((reportErr: unknown) =>
        console.error(`[bot] could not record delivery ${event.deliveryId} as failed:`, reportErr)
      );
    }
  });
}
