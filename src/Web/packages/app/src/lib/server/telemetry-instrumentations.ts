import type { InstrumentationConfigMap } from "@opentelemetry/auto-instrumentations-node";
import { capabilityRedactingInstrumentations } from "#lib/server/telemetry-redaction.js";

/**
 * The options of `getNodeAutoInstrumentations` for the web server: the redacting hooks of
 * {@link capabilityRedactingInstrumentations}, and no socket.io instrumentation. That
 * instrumentation starts a span for every message a namespace sends or receives; the bridge's
 * pushes have no root of their own, so an open browser connection adds them to one trace without
 * end, past what a collector accepts. It traces no connection by default (a connection is a
 * reserved event it skips), so none of its spans is worth keeping. `enabled: false` here also wins
 * over `OTEL_NODE_ENABLED_INSTRUMENTATIONS`.
 */
export const autoInstrumentationOptions = {
  ...capabilityRedactingInstrumentations,
  "@opentelemetry/instrumentation-socket.io": { enabled: false },
} satisfies InstrumentationConfigMap;
