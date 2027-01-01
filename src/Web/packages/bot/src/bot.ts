import { Chat } from "chat";
import type { Adapter } from "chat";
import { createBotState } from "./lib/bot-state.js";
import { errorMessage } from "./lib/error-message.js";
import { createChatLogger } from "./lib/chat-logger.js";
import { createLogger } from "./lib/logger.js";
import { PLATFORMS, isRelaySetting, type PlatformSettings } from "./platforms/registry.js";
import { RelayDiscordAdapter } from "./adapters/relay-discord.js";
import type { PlatformModule } from "./platforms/platform.js";

export type { PlatformCredentials } from "./platforms/platform.js";

const logger = createLogger();

export interface BotOptions {
  platforms?: PlatformSettings;
  postgresUrl: string;
}

/** The SDK lists its adapters nowhere public, and a platform that cannot run has to leave that list. */
function heldAdapters(bot: Chat): Map<string, Adapter> {
  const held: unknown = Reflect.get(bot, "adapters");
  if (!(held instanceof Map))
    throw new Error("The chat SDK no longer keeps its adapters in a map.");
  return held;
}

/**
 * The platforms the bot can send on and take webhooks for. A platform that failed to start is not
 * one.
 */
export function runningPlatforms(bot: Chat): string[] {
  return [...heldAdapters(bot).keys()].map(String);
}

/** The running platforms the bot reaches through Nocturne Relay. */
export function relayedPlatforms(bot: Chat): string[] {
  return [...heldAdapters(bot)]
    .filter(([, adapter]) => adapter instanceof RelayDiscordAdapter)
    .map(([name]) => String(name));
}

const failedToInitialize = new WeakMap<Chat, Set<string>>();

/**
 * The platforms the bot left out because their adapter failed to initialise. That can pass (a slow
 * or blocked network), so a new bot may run them. A platform whose adapter could not be created
 * lacks a credential, which a new bot would lack too, and is not listed.
 */
export function platformsFailedToInitialize(bot: Chat): string[] {
  return [...(failedToInitialize.get(bot) ?? [])];
}

/**
 * Chat initialises its adapters together and fails whole when one throws. An adapter that throws is
 * taken out of the bot instead, with its webhook, so it neither sends nor answers.
 */
function leaveOnFailedInitialize(bot: Chat, platform: PlatformModule, adapter: Adapter): void {
  const initialize = adapter.initialize.bind(adapter);
  adapter.initialize = async (chat) => {
    try {
      await initialize(chat);
    } catch (error) {
      logger.error(
        `${platform.displayName} is not running: its adapter failed to initialise: ${errorMessage(error)}`
      );
      heldAdapters(bot).delete(platform.name);
      failedToInitialize.get(bot)?.add(platform.name);
      Reflect.deleteProperty(bot.webhooks, platform.name);
    }
  };
}

export function createBot(options: BotOptions): Chat {
  const adapters: Record<string, Adapter> = {};
  const created: Array<[PlatformModule, Adapter]> = [];

  for (const entry of PLATFORMS) {
    const platform: PlatformModule = entry;
    const setting = options.platforms?.[entry.name];
    if (!setting) continue;
    logger.info(
      `Enabling ${platform.displayName} adapter${isRelaySetting(setting) ? " through Nocturne Relay" : ""}`
    );
    try {
      const adapter = isRelaySetting(setting)
        ? platform.createRelayAdapter?.(setting.relay)
        : platform.createAdapter(typeof setting === "object" ? setting : undefined);
      if (!adapter) continue;
      adapters[platform.name] = adapter;
      created.push([platform, adapter]);
    } catch (error) {
      logger.error(
        `${platform.displayName} is not running: its adapter could not be created: ${errorMessage(error)}`
      );
    }
  }

  if (Object.keys(adapters).length === 0) {
    logger.warn("No platform adapters configured.");
  }

  const bot = new Chat({
    userName: "nocturne",
    adapters,
    logger: createChatLogger("chat"),
    // A typed command holds its thread for its API calls; the default drops a second command sent
    // meanwhile, or each but one of a batch Meta delivers again after an outage.
    concurrency: "concurrent",
    state: createBotState(options.postgresUrl),
  });

  failedToInitialize.set(bot, new Set());
  for (const [platform, adapter] of created) leaveOnFailedInitialize(bot, platform, adapter);
  return bot;
}
