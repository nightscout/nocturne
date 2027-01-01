import { errorMessage, errorText } from "./error-message.js";
import { withoutPlatformTokens } from "./platform-tokens.js";

/** Where a message goes: the stored destination, the platform's thread, or both. */
export interface Address {
  destination?: string;
  threadId?: string;
}

/** A shorter part of a thread id, such as Discord's `@me`, names nobody. */
export const SHORTEST_ID = 5;

const HIDDEN = "(destination)";

/**
 * What is an address in any chat: a thread id, an email address, a phone number or a chat id, and
 * the id of a WhatsApp message, which holds the phone number in base64. A platform can quote one
 * that the bot was not given, such as the new number of a WhatsApp user. An id of Nocturne's own
 * can hold as many digits in a row, so it is matched too, and kept. What follows an `@` in the path
 * of a package is its version.
 */
const ADDRESS_SHAPES = [
  /\b(?:discord|slack|telegram|whatsapp|resend):[^\s"',)]+/g,
  /[^\s@/"'<>():,;]{1,64}@(?!\d+\.\d+\.\d+(?![\d.]))[^\s@/"'<>():,;]+/g,
  /wamid\.[^\s"',]+/g,
  /([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})|\+?\d{9,}/gi,
];

/**
 * `text` with each `part` replaced, in whatever case it is written: an email address can come back
 * in another.
 */
function hide(text: string, part: string): string {
  const [lowerText, lowerPart] = [text.toLowerCase(), part.toLowerCase()];
  // A few letters change their length in lower case, and then the positions do not match.
  if (lowerText.length !== text.length) return text.replaceAll(part, HIDDEN);
  let shown = "";
  let from = 0;
  for (let at; (at = lowerText.indexOf(lowerPart, from)) >= 0; from = at + lowerPart.length)
    shown += text.slice(from, at) + HIDDEN;
  return shown + text.slice(from);
}

/**
 * `text` without the destination, the thread id and the ids in it, any other address, and the token
 * of a platform. The token goes first: the id before it is how it is known.
 */
export function unaddressed(text: string, { destination, threadId }: Address): string {
  // The first part of a thread id is the name of the platform.
  const ids = (threadId?.split(":").slice(1) ?? []).filter((id) => id.length >= SHORTEST_ID);
  const hidden = [threadId, destination, destination?.replace(/^\+/, ""), ...ids]
    .filter((part): part is string => !!part)
    .sort((a, b) => b.length - a.length);
  return ADDRESS_SHAPES.reduce(
    (shown, shape) =>
      shown.replace(shape, (_, kept: unknown) => (typeof kept === "string" ? kept : HIDDEN)),
    hidden.reduce(hide, withoutPlatformTokens(text))
  );
}

/**
 * A failed send for a log line and for the reason the API keeps. The chat adapters and the
 * platforms quote the address they were given, in the message, the stack and the errors wrapped in
 * it, so the error itself is not logged.
 */
export function sendFailureText(error: unknown, address: Address): { log: string; reason: string } {
  return {
    log: unaddressed(errorText(error), address),
    reason: unaddressed(errorMessage(error), address),
  };
}
