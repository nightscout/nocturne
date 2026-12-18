import {
  getNodeAutoInstrumentations,
  type InstrumentationConfigMap,
} from "@opentelemetry/auto-instrumentations-node";
import { afterEach, describe, expect, it, vi } from "vitest";
import { autoInstrumentationOptions } from "./telemetry-instrumentations";

const SOCKET_IO = "@opentelemetry/instrumentation-socket.io";

/** The names of the instrumentations the options load, unpatched again once listed. */
function loaded(options?: InstrumentationConfigMap): string[] {
  const instrumentations = getNodeAutoInstrumentations(options);
  for (const instrumentation of instrumentations) instrumentation.disable();
  return instrumentations.map((instrumentation) => instrumentation.instrumentationName);
}

describe("autoInstrumentationOptions", () => {
  afterEach(() => {
    vi.unstubAllEnvs();
  });

  it("loads no socket.io instrumentation, which the bundle loads by default", () => {
    expect(loaded()).toContain(SOCKET_IO);
    expect(loaded(autoInstrumentationOptions)).not.toContain(SOCKET_IO);
  });

  it("keeps every other instrumentation of the bundle", () => {
    const expected = loaded().filter((name) => name !== SOCKET_IO);
    expect(loaded(autoInstrumentationOptions)).toEqual(expected);
  });

  it("loads no socket.io instrumentation when the environment names it", () => {
    vi.stubEnv("OTEL_NODE_ENABLED_INSTRUMENTATIONS", "socket.io,http,undici");
    expect(loaded(autoInstrumentationOptions)).toEqual([
      "@opentelemetry/instrumentation-http",
      "@opentelemetry/instrumentation-undici",
    ]);
  });
});
