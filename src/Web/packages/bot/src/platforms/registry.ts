import { discord } from "./discord.js";
import { slack } from "./slack.js";
import { telegram } from "./telegram.js";
import { whatsapp } from "./whatsapp.js";
import { resend } from "./resend.js";
import type { PlatformCredentials as StoredPlatformSettings } from "@nocturne/api-client";
import type { ChannelKind, PlatformCredentials, PlatformModule } from "./platform.js";
import type { RelayChatConnection } from "../adapters/relay-discord.js";

/** Every platform the bot can run on. */
export const PLATFORMS = [
  discord,
  slack,
  telegram,
  whatsapp,
  resend,
] as const satisfies readonly PlatformModule[];

export type PlatformName = (typeof PLATFORMS)[number]["name"];

/** A platform that goes through Nocturne Relay. */
export interface RelaySetting {
  relay: RelayChatConnection;
}

/**
 * Per platform: its credentials, `true` to read them from the environment, the relay connection it
 * goes through, or `false` when off.
 */
export type PlatformSettings = Partial<
  Record<PlatformName, PlatformCredentials | RelaySetting | boolean>
>;

/** The platforms Nocturne Relay offers this instance, by name, with the connection to each. */
export type RelayOffers = Partial<Record<PlatformName, RelayChatConnection>>;

export function isRelaySetting(
  setting: PlatformCredentials | RelaySetting | boolean | undefined
): setting is RelaySetting {
  return typeof setting === "object" && "relay" in setting;
}

const BY_NAME = new Map<string, PlatformModule>(PLATFORMS.map((p) => [p.name, p]));

const CHANNEL_TARGETS = new Map<string, { platform: PlatformModule; kind: ChannelKind }>(
  PLATFORMS.flatMap((platform: PlatformModule) =>
    Object.entries(platform.channelTypes).map(([type, kind]) => [type, { platform, kind }] as const)
  )
);

export function platformModule(name: string): PlatformModule | undefined {
  return BY_NAME.get(name);
}

/** The name a user knows the chat platform by, from its adapter name. */
export function platformName(name: string): string {
  return platformModule(name)?.displayName ?? name.charAt(0).toUpperCase() + name.slice(1);
}

/**
 * Where a user picks the default of their linked accounts on `name`, or null where there is no such
 * page.
 */
export function defaultLinkSetting(name: string): string | null {
  return platformModule(name)?.defaultLinkSetting ?? null;
}

/** The platform an alert channel type is delivered on, and how it is addressed there. */
export function channelTarget(
  channelType: string
): { platform: PlatformModule; kind: ChannelKind } | undefined {
  return CHANNEL_TARGETS.get(channelType);
}

/**
 * Which platforms run, and with which credentials. Stored settings own their platform: a disabled
 * entry turns it off whatever the environment holds. A platform with no stored settings, or every
 * platform when the settings could not be read (`null`), runs when the environment configures it,
 * and otherwise through Nocturne Relay when the relay offers it. When the settings could not be
 * read, no platform goes through the relay: a stored entry may own it.
 */
export function resolvePlatforms(
  stored: readonly StoredPlatformSettings[] | null,
  env: NodeJS.ProcessEnv = process.env,
  relay: RelayOffers = {}
): PlatformSettings {
  const settings: PlatformSettings = {};
  for (const platform of PLATFORMS) {
    const entry = stored?.find((s) => s.category === platform.name);
    const offer = relay[platform.name];
    settings[platform.name] = entry
      ? !!entry.enabled && platform.fromSettings(entry.fields ?? {}, env)
      : platform.configuredInEnvironment(env) ||
        (stored !== null &&
          offer !== undefined &&
          "createRelayAdapter" in platform && { relay: offer });
  }
  return settings;
}
