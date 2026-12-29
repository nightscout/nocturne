import { defineEnvVars } from "@sveltejs/kit/env";

/** Every variable here may be unset; a variable without a schema must be set for the app to start. */
const optional = { schema: (value: string | undefined) => value };

export const variables = defineEnvVars({
  NOCTURNE_API_URL: optional,
  PUBLIC_API_URL: { ...optional, public: true },
  PUBLIC_DEFAULT_LANGUAGE: { ...optional, public: true },
  PUBLIC_PAGE_COUNTS_ENABLED: {
    public: true,
    schema: (value: string | undefined) => value?.trim().toLowerCase() !== "false",
    description:
      "False when the operator turned page counts off; set with the API's Telemetry:PageCounts:Enabled.",
  },
  INSTANCE_KEY: optional,
  /**
   * How many X-Forwarded-For entries, from the right, trusted hops wrote: the API's setting of the
   * same name.
   */
  ForwardedHeaders__ForwardLimit: optional,
  /**
   * The proxies whose X-Forwarded-For entry counts, as comma-separated addresses and CIDR ranges:
   * the API's settings of the same names.
   */
  ForwardedHeaders__KnownProxies: optional,
  ForwardedHeaders__KnownNetworks: optional,
  MARKETING_URL: optional,
  ALLOWED_FRAME_ANCESTORS: optional,
  CONTENT_SECURITY_POLICY_REPORT_ONLY: { schema: (value: string | undefined) => value === "true" },
  NOCTURNE_DEV_AUTO_LOGIN: optional,
  DISCORD_APPLICATION_ID: optional,
  DISCORD_CLIENT_SECRET: optional,
});
