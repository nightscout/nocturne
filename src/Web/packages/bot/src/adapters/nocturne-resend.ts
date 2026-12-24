import { createResendAdapter, type ResendAdapterConfig } from "@resend/chat-sdk-adapter";

/** Resend's refusal of an email, with the HTTP status that says whether it can pass. */
export class ResendSendError extends Error {
  readonly statusCode: number | null;

  constructor(error: ResendRefusal) {
    super(`Failed to send email: ${error.message}`);
    this.name = "ResendSendError";
    this.statusCode = error.statusCode;
  }
}

interface ResendRefusal {
  message: string;
  statusCode: number | null;
}

/** The part of Resend's client that sends. */
interface ResendClient {
  emails: { send: (...args: unknown[]) => Promise<{ error: ResendRefusal | null }> };
}

/**
 * The stock adapter, with the status of a refused email on its error. It throws the text alone, so
 * an email refused for good, one that was not sent and one that may have been look the same.
 */
export function createNocturneResendAdapter(config: ResendAdapterConfig) {
  const adapter = createResendAdapter(config);
  // The client is private to the adapter, which makes it on first use.
  const makeClient: unknown = Reflect.get(adapter, "getResend");
  if (typeof makeClient !== "function") return adapter;

  const wrapped = new WeakSet<ResendClient>();
  Reflect.set(adapter, "getResend", () => {
    const client: ResendClient = makeClient.call(adapter);
    if (!wrapped.has(client)) {
      wrapped.add(client);
      const send = client.emails.send.bind(client.emails);
      client.emails.send = async (...args) => {
        const answer = await send(...args);
        if (answer.error) throw new ResendSendError(answer.error);
        return answer;
      };
    }
    return client;
  });
  return adapter;
}
