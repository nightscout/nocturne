import { describe, expect, it } from "vitest";
import { ChatSendFailure } from "@nocturne/api-client";
import { RelayDiscordError } from "../adapters/relay-discord.js";
import { metaFailureOf, sendFailureOf, unsentFailureOf } from "./send-failure.js";

const { NotSent, Refused, Unknown } = ChatSendFailure;
const refusedConnection = Object.assign(new Error("connect"), { code: "ECONNREFUSED" });
/** An error of a chat adapter: its code, and the error of the request it wraps. */
const adapterError = (code: string, originalError?: Error) =>
  Object.assign(new Error(code), { adapter: "telegram", code, originalError });
const relayError = (error: string, relayFault = false) =>
  new RelayDiscordError({ ok: false, error, relayFault });
const slackError = (error: string) =>
  Object.assign(new Error(error), { code: "slack_webapi_platform_error", data: { error } });

describe("sendFailureOf", () => {
  it.each<[string, unknown, ChatSendFailure]>([
    ["a rate limit", adapterError("RATE_LIMITED"), NotSent],
    ["a connection that was never made", refusedConnection, NotSent],
    ["a wrapped connection failure", adapterError("NETWORK_ERROR", refusedConnection), NotSent],
    [
      "a fetch that names its cause",
      new TypeError("fetch failed", { cause: refusedConnection }),
      NotSent,
    ],
    [
      "a WhatsApp account limit, which comes with status 400",
      Object.assign(adapterError("RATE_LIMITED"), { status: 400, errorCode: 80007 }),
      NotSent,
    ],
    ["a blocked bot", adapterError("PERMISSION_DENIED"), Refused],
    ["a status 403", Object.assign(new Error("no"), { status: 403 }), Refused],
    ["a status 429", Object.assign(new Error("slow down"), { status: 429 }), NotSent],
    ["a status 502", Object.assign(new Error("bad gateway"), { status: 502 }), Unknown],
    ["a connection that was lost", adapterError("NETWORK_ERROR"), Unknown],
    ["a timeout", new DOMException("timed out", "TimeoutError"), Unknown],
    ["an error nothing knows", new Error("?"), Unknown],
    ["no error at all", undefined, Unknown],
    ["Slack's own refusal", slackError("channel_not_found"), Refused],
    ["Slack's rate limit", slackError("ratelimited"), NotSent],
    ["Slack's own fault", slackError("internal_error"), Unknown],
    ["a relay that is not connected", relayError("not_connected", true), NotSent],
    ["a relay that lost sight of the send", relayError("timeout"), Unknown],
    ["a fault of the relay nothing knows", relayError("new_code", true), Unknown],
    ["Discord's refusal through the relay", relayError("discord_refused"), Refused],
  ])("reads %s", (_, error, expected) => {
    expect(sendFailureOf(error)).toBe(expected);
  });

  it("ends on an error that is its own cause", () => {
    const error = new Error("loop");
    error.cause = error;

    expect(sendFailureOf(error)).toBe(Unknown);
  });
});

describe("unsentFailureOf", () => {
  it("reads an unknown error before the post as not sent, and keeps a refusal", () => {
    expect(unsentFailureOf(new Error("?"))).toBe(NotSent);
    expect(unsentFailureOf(adapterError("PERMISSION_DENIED"))).toBe(Refused);
  });
});

describe("metaFailureOf", () => {
  it("reads a reason that can pass as not sent, and any other as a refusal", () => {
    expect(metaFailureOf([131000])).toBe(NotSent);
    expect(metaFailureOf([131026])).toBe(Refused);
    expect(metaFailureOf([undefined])).toBe(Refused);
  });
});
