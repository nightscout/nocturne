import { createNocturneResendAdapter } from "../adapters/nocturne-resend.js";
import { PLATFORM_DISPLAY_NAMES } from "./display-names.js";
import type { PlatformModule } from "./platform.js";

export const resend = {
  name: "resend",
  displayName: PLATFORM_DISPLAY_NAMES.resend,
  commands: "none",
  webhookMethods: ["POST"],
  channelTypes: { resend_email: "direct" },
  fromSettings: (fields, env) =>
    fields["apiKey"] || env.RESEND_API_KEY
      ? {
          enabled: true,
          fromAddress: fields["fromAddress"],
          fromName: fields["fromName"],
          apiKey: fields["apiKey"],
          webhookSecret: fields["webhookSecret"],
        }
      : false,
  configuredInEnvironment: (env) => !!(env.RESEND_API_KEY && env.RESEND_FROM_ADDRESS),
  createAdapter: (credentials) =>
    credentials
      ? createNocturneResendAdapter({
          fromAddress: credentials.fromAddress!,
          fromName: credentials.fromName,
          apiKey: credentials.apiKey!,
          webhookSecret: credentials.webhookSecret,
        })
      : // The API key and the webhook secret come from the environment.
        createNocturneResendAdapter({
          fromAddress: process.env.RESEND_FROM_ADDRESS!,
          fromName: process.env.RESEND_FROM_NAME,
        }),
} as const satisfies PlatformModule;
