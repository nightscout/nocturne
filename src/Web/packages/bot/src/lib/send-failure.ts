import { ChatSendFailure } from "@nocturne/api-client";
import { RelayDiscordError } from "../adapters/relay-discord.js";

/** Errors of a request that never reached the platform. */
const NOT_CONNECTED = new Set([
  "ECONNREFUSED",
  "ENOTFOUND",
  "EAI_AGAIN",
  "EHOSTUNREACH",
  "ENETUNREACH",
  "UND_ERR_CONNECT_TIMEOUT",
]);

/** The chat adapters' error codes for an answer that says nothing was sent. */
const ADAPTER_REFUSALS = new Set([
  "AUTH_FAILED",
  "NOT_FOUND",
  "PERMISSION_DENIED",
  "VALIDATION_ERROR",
]);

const SLACK_RATE_LIMITS = new Set(["ratelimited", "rate_limited"]);
/** Slack's errors on its own side, after which part of the request may have taken effect. */
const SLACK_FAULTS = new Set([
  "fatal_error",
  "internal_error",
  "request_timeout",
  "service_unavailable",
]);

/** The relay's errors that end a send before Discord sees it, and that can pass. */
const RELAY_NOT_SENT = new Set([
  "busy",
  "entitlement_ended",
  "invalid_proof",
  "limit_reached",
  "not_connected",
  "not_held_here",
  "rate_limited",
]);
/** The relay's errors for a send it lost sight of. */
const RELAY_UNKNOWN = new Set(["api_unreachable", "discord_unavailable", "timeout"]);

/** Meta's error codes for a message it did not deliver for a reason that can pass. */
const META_TRANSIENT = new Set([1, 2, 4, 80007, 130429, 131000, 131016, 131048, 131056, 133004]);

const field = (source: unknown, name: string): unknown =>
  typeof source === "object" && source !== null ? Reflect.get(source, name) : undefined;

function ofStatus(status: number): ChatSendFailure {
  if (status === 429) return ChatSendFailure.NotSent;
  return status >= 400 && status < 500 ? ChatSendFailure.Refused : ChatSendFailure.Unknown;
}

function ofRelay(error: RelayDiscordError): ChatSendFailure {
  if (RELAY_NOT_SENT.has(error.code)) return ChatSendFailure.NotSent;
  return RELAY_UNKNOWN.has(error.code) || error.relayFault
    ? ChatSendFailure.Unknown
    : ChatSendFailure.Refused;
}

/** What one error of a chain says, or null for the next to say. */
function ofOne(error: unknown): ChatSendFailure | null {
  if (error instanceof RelayDiscordError) return ofRelay(error);

  const metaCode = field(error, "errorCode");
  if (typeof metaCode === "number" && META_TRANSIENT.has(metaCode)) return ChatSendFailure.NotSent;

  // Meta's rate limits come with status 400, so the code is read first.
  const code = field(error, "code");
  if (code === "RATE_LIMITED" || code === "slack_webapi_rate_limited_error")
    return ChatSendFailure.NotSent;

  const status = field(error, "status") ?? field(error, "statusCode");
  if (typeof status === "number") return ofStatus(status);

  const slackError = field(field(error, "data"), "error");
  if (typeof slackError === "string") {
    if (SLACK_RATE_LIMITS.has(slackError)) return ChatSendFailure.NotSent;
    return SLACK_FAULTS.has(slackError) ? ChatSendFailure.Unknown : ChatSendFailure.Refused;
  }

  if (typeof code !== "string") return null;
  if (NOT_CONNECTED.has(code)) return ChatSendFailure.NotSent;
  return ADAPTER_REFUSALS.has(code) ? ChatSendFailure.Refused : null;
}

/** An error and what it wraps, from the outside in. */
export function errorChain(error: unknown): unknown[] {
  const chain = new Set<unknown>();
  for (let at = error; at !== undefined && at !== null && !chain.has(at);) {
    chain.add(at);
    at = field(at, "originalError") ?? field(at, "original") ?? field(at, "cause");
  }
  return [...chain];
}

/**
 * What a failed post to a chat platform says about the message: refused for good, not sent, or
 * unknown, when it may have arrived. An adapter wraps the error of its request, so the chain is
 * read from the outside in, and an error nothing here knows is unknown.
 */
export function sendFailureOf(error: unknown): ChatSendFailure {
  for (const at of errorChain(error)) {
    const found = ofOne(at);
    if (found) return found;
  }
  return ChatSendFailure.Unknown;
}

/** As {@link sendFailureOf} for an error before the post: whatever went wrong, no message went out. */
export function unsentFailureOf(error: unknown): ChatSendFailure {
  const failure = sendFailureOf(error);
  return failure === ChatSendFailure.Unknown ? ChatSendFailure.NotSent : failure;
}

/** What Meta's error codes for a message it accepted and then failed say: it never arrived. */
export function metaFailureOf(codes: readonly (number | undefined)[]): ChatSendFailure {
  return codes.some((code) => code !== undefined && META_TRANSIENT.has(code))
    ? ChatSendFailure.NotSent
    : ChatSendFailure.Refused;
}
