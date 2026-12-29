export {
  createBot,
  platformsFailedToInitialize,
  relayedPlatforms,
  runningPlatforms,
  type BotOptions,
  type PlatformCredentials,
} from "./bot.js";
export { AlertDeliveryHandler } from "./alerts/deliver.js";
export { reportOutcome, type OutcomeReport } from "./lib/alert-report.js";
export { AlertCard, AcknowledgedCard, ActiveAlertsCard } from "./cards/alert.js";
export { GlucoseCard } from "./cards/glucose.js";
export { registerAllCommands } from "./commands/index.js";
export { DISCORD_COMMAND_MANIFEST, type SlashCommandDefinition } from "./commands/manifest.js";
export { createStateToken, resolveStateToken } from "./lib/state-tokens.js";
export {
  runWithContext,
  getApi,
  getUnscopedApi,
  getScopedApiFactory,
  getResolvedLink,
  runWithResolvedLink,
} from "./lib/request-context.js";
export type { BotRequestContext, ResolvedLink } from "./lib/request-context.js";
export { requireLink, requireLinkForAction } from "./lib/require-link.js";
export { errorMessage, fitFailureError } from "./lib/error-message.js";
export { unsentFailureOf } from "./lib/send-failure.js";
export { platformHandle } from "./lib/platform-handle.js";
export {
  platformModule,
  resolvePlatforms,
  type PlatformSettings,
  type RelayOffers,
} from "./platforms/registry.js";
export {
  RelayDiscordAdapter,
  RelayDiscordError,
  parseRelayInbound,
  type RelayChatConnection,
  type RelayDiscordTransport,
  type RelayInbound,
} from "./adapters/relay-discord.js";
export { formatGlucose, trendArrow, TREND_ARROWS } from "./lib/format.js";
export type {
  BotApiClient,
  ChatAlertDispatch,
  ChatRelayNoticeDispatch,
  AlertPayload,
  DirectoryCandidate,
  AcknowledgementOutcome,
  AcknowledgementResult,
  ChatAccount,
  LinkedMemberRead,
} from "./types.js";
