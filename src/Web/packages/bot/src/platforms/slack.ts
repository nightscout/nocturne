import { AccentedSlackAdapter } from "../adapters/accented-slack.js";
import { createChatLogger } from "../lib/chat-logger.js";
import { PLATFORM_DISPLAY_NAMES } from "./display-names.js";
import type { PlatformModule } from "./platform.js";

type WebClientLogger = NonNullable<
  NonNullable<
    NonNullable<ConstructorParameters<typeof AccentedSlackAdapter>[0]>["webClientOptions"]
  >["logger"]
>;

/** Slack's client logs too. The bot's log has one level, so the client cannot set another. */
const webClientLogger: WebClientLogger = {
  ...createChatLogger("slack client"),
  setLevel: () => {},
  // eslint-disable-next-line @typescript-eslint/consistent-type-assertions -- the enum is in a package of the adapter
  getLevel: () => "info" as ReturnType<WebClientLogger["getLevel"]>,
  setName: () => {},
};

/**
 * One try, with an end. The API tries a failed alert again with the newest reading, and the
 * client's own tries, for half an hour, would deliver old readings beside it.
 */
const webClientOptions = {
  retryConfig: { retries: 0 },
  rejectRateLimitedCalls: true,
  timeout: 30_000,
  logger: webClientLogger,
};

const logger = createChatLogger("slack");

export const slack = {
  name: "slack",
  displayName: PLATFORM_DISPLAY_NAMES.slack,
  commands: "slash",
  webhookMethods: ["POST"],
  channelTypes: { slack_dm: "direct", slack_channel: "channel" },
  fromSettings: (fields) => ({
    enabled: true,
    botToken: fields["botToken"],
    signingSecret: fields["signingSecret"],
  }),
  configuredInEnvironment: (env) => !!(env.SLACK_BOT_TOKEN && env.SLACK_SIGNING_SECRET),
  createAdapter: (credentials) =>
    credentials
      ? new AccentedSlackAdapter({
          botToken: credentials.botToken!,
          signingSecret: credentials.signingSecret!,
          webClientOptions,
          logger,
        })
      : new AccentedSlackAdapter({ webClientOptions, logger }),
} as const satisfies PlatformModule;
