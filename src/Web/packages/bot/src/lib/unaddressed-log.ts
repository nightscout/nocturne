import { errorText } from "./error-message.js";
import { SHORTEST_ID, unaddressed } from "./unaddressed.js";

/** The names the chat adapters log an address, or an id that holds one, under. */
const ADDRESS_KEYS = new Set([
  "authorId",
  "authorUserId",
  "channel",
  "channelId",
  "conversationId",
  "droppedId",
  "installationId",
  "lockKey",
  "messageId",
  "threadId",
  "userId",
]);

const isBranch = (value: unknown): value is object => {
  if (typeof value !== "object" || value === null) return false;
  if (Array.isArray(value)) return true;
  const prototype: unknown = Object.getPrototypeOf(value);
  return prototype === Object.prototype || prototype === null;
};

/** The addresses that the fields of a log line name, since its texts can quote them. */
function addressesIn(value: object, found = new Set<string>(), seen = new Set<object>()) {
  if (seen.has(value)) return found;
  seen.add(value);
  for (const [key, held] of Object.entries(value)) {
    if (isBranch(held)) addressesIn(held, found, seen);
    else if (ADDRESS_KEYS.has(key) && (typeof held === "string" || typeof held === "number")) {
      const id = String(held);
      found.add(id);
      // The id of a Telegram message starts with the chat.
      const chat = /^[-+]?\d+(?=:)/.exec(id)?.[0];
      if (chat) found.add(chat);
    }
  }
  return found;
}

/**
 * The fields of a log line without the address of a chat in any of them. An error becomes its text:
 * its own fields can hold the request it failed on, with the address and the token.
 */
export function unaddressedFields(fields: Record<string, unknown>): Record<string, unknown> {
  const quoted = [...addressesIn(fields)].filter((address) => address.length >= SHORTEST_ID);
  const clean = (text: string) =>
    quoted.reduce((shown, threadId) => unaddressed(shown, { threadId }), unaddressed(text, {}));

  const seen = new Set<object>();
  const shownOf = (value: unknown): unknown => {
    if (typeof value === "string") return clean(value);
    if (typeof value === "number" || typeof value === "bigint") {
      const text = clean(String(value));
      return text === String(value) ? value : text;
    }
    if (typeof value !== "object" || value === null) return value;
    if (value instanceof Error) return clean(errorText(value));
    if (value instanceof Date) return value.toJSON();
    if (!isBranch(value)) return clean(String(value));
    if (seen.has(value)) return "(again)";
    seen.add(value);
    return Array.isArray(value) ? value.map(shownOf) : shownFields(value);
  };
  const shownFields = (held: object) =>
    Object.fromEntries(Object.entries(held).map(([key, item]) => [key, shownOf(item)]));

  return shownFields(fields);
}
