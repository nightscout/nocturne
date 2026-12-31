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

const DEEPEST = 6;

const isPlain = (value: object) => {
  const prototype: unknown = Object.getPrototypeOf(value);
  return prototype === Object.prototype || prototype === null;
};

const isId = (value: unknown): value is string | number =>
  (typeof value === "string" && value !== "") || typeof value === "number";

/** The addresses that the fields of a log line name, since its texts can quote them. */
function addressesIn(value: unknown, depth = 0): string[] {
  if (typeof value !== "object" || value === null || value instanceof Error || depth > DEEPEST)
    return [];
  return Object.entries(value).flatMap(([key, held]) =>
    ADDRESS_KEYS.has(key) && isId(held) ? [String(held)] : addressesIn(held, depth + 1)
  );
}

/**
 * The fields of a log line without the address of a chat in any of them. An error becomes its text:
 * its own fields can hold the request it failed on, with the address and the token.
 */
export function unaddressedFields(fields: Record<string, unknown>): Record<string, unknown> {
  const quoted = addressesIn(fields).filter((address) => address.length >= SHORTEST_ID);
  const clean = (text: string) =>
    quoted.reduce((shown, threadId) => unaddressed(shown, { threadId }), unaddressed(text, {}));

  const shownOf = (value: unknown, key: string, depth: number): unknown => {
    if (ADDRESS_KEYS.has(key) && isId(value))
      return unaddressed(String(value), { destination: String(value) });
    if (typeof value === "string") return clean(value);
    if (typeof value === "number" || typeof value === "bigint") {
      const text = clean(String(value));
      return text === String(value) ? value : text;
    }
    if (typeof value !== "object" || value === null) return value;
    if (value instanceof Error) return clean(errorText(value));
    if (depth > DEEPEST) return "(more)";
    if (Array.isArray(value)) return value.map((item: unknown) => shownOf(item, key, depth + 1));
    if (!isPlain(value)) return clean(String(value));
    return shownFields(value, depth + 1);
  };
  const shownFields = (held: object, depth: number) =>
    Object.fromEntries(Object.entries(held).map(([key, item]) => [key, shownOf(item, key, depth)]));

  return shownFields(fields, 0);
}
