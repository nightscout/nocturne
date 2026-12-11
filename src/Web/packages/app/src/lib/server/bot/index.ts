import {
  createBot,
  registerAllCommands,
  resolvePlatforms,
  platformsFailedToInitialize,
  runningPlatforms,
  AlertDeliveryHandler,
  errorMessage,
  fitFailureError,
  type BotOptions,
} from "@nocturne/bot";
import type { BotApiClient, AlertDispatchEvent } from "@nocturne/bot";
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
 * Longer than a command's usual run and a background delivery's {@link BOT_WAIT_MS} wait plus a slow
 * send, so work that holds a replaced bot finishes.
 */
const REPLACED_BOT_GRACE_MS = 60_000;
const HEARTBEAT_MS = 60_000;

let botInstance: Bot | null = null;
let started = false;
let heartbeatClient: ReturnType<typeof createServerApiClient> | null = null;
let heartbeatTimer: ReturnType<typeof setInterval> | null = null;
const ready = Promise.withResolvers<Bot>();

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
  const options: BotOptions = {
    platforms: resolvePlatforms(stored),
    postgresUrl: botPostgresUrl(),
  };

  const bot = createBot(options);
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

/** Tells the API which platforms the current bot runs, an empty list included. */
function reportRunning(): void {
  const apiBaseUrl = getApiBaseUrl();
  if (!botInstance || !apiBaseUrl) return;
  heartbeatClient ??= createServerApiClient(apiBaseUrl, fetch, {
    hashedInstanceKey: getHashedInstanceKey(),
    extraHeaders: { "X-Forwarded-Proto": "https" },
  });
  heartbeatClient.system
    .heartbeat({ platforms: runningPlatforms(botInstance), service: "bot" })
    .catch((err: unknown) => {
      console.warn("[bot] heartbeat failed:", err);
    });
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
export function handleBotDispatch(event: AlertDispatchEvent, api: BotApiClient): Promise<void> {
  return trackDelivery(event.deliveryId, api, async () => {
    try {
      const bot = await getBot();
      await new AlertDeliveryHandler(bot, api).deliver(event);
    } catch (err) {
      console.error(`[bot] alert delivery ${event.deliveryId} failed before it was sent:`, err);
      try {
        await api.alerts.markFailed(event.deliveryId, {
          error: fitFailureError(errorMessage(err)),
        });
      } catch (reportErr) {
        console.error(`[bot] could not record delivery ${event.deliveryId} as failed:`, reportErr);
      }
    }
  });
}
