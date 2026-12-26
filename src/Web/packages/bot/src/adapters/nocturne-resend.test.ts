import { readFileSync, realpathSync } from "node:fs";
import { createRequire } from "node:module";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ChatSendFailure } from "@nocturne/api-client";
import { sendFailureOf } from "../lib/send-failure.js";

const ADAPTER = realpathSync("node_modules/@resend/chat-sdk-adapter/dist/adapter.js");
const { Resend } = createRequire(ADAPTER)("resend");

// The real adapter needs React, which this package does not have. This one makes and calls Resend's
// real client as it does, which the last test checks.
vi.mock("@resend/chat-sdk-adapter", () => ({
  createResendAdapter: () => ({
    client: null,
    getResend() {
      return (this.client ??= new Resend("re_test"));
    },
    async postMessage(this: { getResend(): InstanceType<typeof Resend> }) {
      const response = await this.getResend().emails.send({ to: ["alerts@example.org"] });
      if (response.error) throw new Error(`Failed to send email: ${response.error.message}`);
      return { id: response.data.id };
    },
  }),
}));
const { createNocturneResendAdapter } = await import("./nocturne-resend.js");

const { NotSent, Refused, Unknown } = ChatSendFailure;

async function send(answer: () => Promise<Response>) {
  vi.stubGlobal("fetch", vi.fn(answer));
  const adapter = createNocturneResendAdapter({ fromAddress: "bot@example.org" });
  return adapter.postMessage("resend:thread", "An alert");
}

const refusal = (statusCode: number, name: string) => async () =>
  Response.json({ statusCode, name, message: "No" }, { status: statusCode });

describe("the Resend adapter", () => {
  afterEach(() => vi.unstubAllGlobals());

  it.each<[string, () => Promise<Response>, ChatSendFailure]>([
    ["a wrong API key", refusal(401, "invalid_api_key"), Refused],
    ["an address it does not take", refusal(422, "validation_error"), Refused],
    ["a rate limit", refusal(429, "rate_limit_exceeded"), NotSent],
    ["a fault of its own", refusal(500, "application_error"), Unknown],
    ["no answer", () => Promise.reject(new TypeError("fetch failed")), Unknown],
  ])("says what %s means for the email", async (_, answer, expected) => {
    const error = await send(answer).then(
      () => undefined,
      (e: unknown) => e
    );

    expect(String(error)).toContain("Failed to send email");
    expect(sendFailureOf(error)).toBe(expected);
  });

  it("sends an email it takes", async () => {
    const sent = await send(async () => Response.json({ id: "email-1" }));

    expect(sent.id).toBe("email-1");
  });

  it("is the one whose client this wraps", () => {
    const source = readFileSync(ADAPTER, "utf8");

    expect(source).toMatch(
      /const resend = this\.getResend\(\);[\s\S]*await resend\.emails\.send\(/
    );
  });
});
