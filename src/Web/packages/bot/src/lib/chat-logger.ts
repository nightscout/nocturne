import type { Logger } from "chat";
import { createLogger } from "./logger.js";

/**
 * The fields of the chat adapters' log lines that hold no part of a message, apart from the name of
 * a command. A text under any other name is left out: an adapter logs a message, a card or a
 * request under many names, and a new version can add one.
 */
const FIELDS_WITHOUT_CONTENT = new Set([
  "action",
  "actionId",
  "activityId",
  "adapter",
  "adapters",
  "allowedUpdates",
  "authorId",
  "authorUserId",
  "body",
  "botId",
  "botUserId",
  "callbackId",
  "callbackOrigin",
  "callbackQueryId",
  "channel",
  "channelId",
  "chunkType",
  "command",
  "connectionId",
  "contentType",
  "contextId",
  "conversationId",
  "deliveryId",
  "details",
  "droppedId",
  "error",
  "eventId",
  "guildId",
  "id",
  "installationId",
  "interactionId",
  "lockKey",
  "mediaGroupId",
  "mediaId",
  "messageId",
  "method",
  "mode",
  "path",
  "phoneNumberId",
  "publicKey",
  "publicKeyPrefix",
  "publicKeySuffix",
  "reason",
  "retry_reason",
  "teamId",
  "threadId",
  "threadTs",
  "timestamp",
  "ts",
  "type",
  "updateId",
  "userId",
  "webhookUrl",
]);

const LEFT_OUT = "(left out)";

const shownIn = (name: string, value: unknown): unknown => {
  if (Array.isArray(value)) return value.map((item) => shownIn(name, item));
  // A `body` of text is what a server answered, and one that is an object is what a person sent.
  if (typeof value === "object" && value !== null && !(value instanceof Error)) return LEFT_OUT;
  return typeof value === "string" && !FIELDS_WITHOUT_CONTENT.has(name) ? LEFT_OUT : value;
};

/**
 * The bot's log for the chat library and its adapters, which write to the console themselves when
 * they get none. Their debug lines stay out at every level: many hold what people write.
 */
export function createChatLogger(prefix: string): Logger {
  const write =
    (level: "info" | "warn" | "error") =>
    (message: string, ...details: unknown[]) => {
      const [first, ...rest] = details;
      const fields =
        rest.length === 0 && typeof first === "object" && !(first instanceof Error)
          ? first
          : details.length > 0 && { details };
      const shown = Object.entries({ ...fields }).map(([name, value]) => [
        name,
        shownIn(name, value),
      ]);
      createLogger()[level](`[${prefix}] ${message}`, Object.fromEntries(shown));
    };
  return {
    child: (name) => createChatLogger(`${prefix} ${name}`),
    debug: () => {},
    info: write("info"),
    warn: write("warn"),
    error: write("error"),
  };
}
