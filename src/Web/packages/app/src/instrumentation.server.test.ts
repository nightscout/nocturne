import type { SdkLogRecord } from "@opentelemetry/sdk-logs";
import type { NodeSDKConfiguration } from "@opentelemetry/sdk-node";
import { afterEach, describe, expect, it, vi } from "vitest";

const { exported, sdkOptions } = vi.hoisted(() => ({
  exported: vi.fn((_records: unknown[], done: (result: { code: number }) => void) =>
    done({ code: 0 })
  ),
  sdkOptions: vi.fn(),
}));

vi.mock("node:module", async (importOriginal) => ({
  ...(await importOriginal<typeof import("node:module")>()),
  register: vi.fn(),
}));
vi.mock("#lib/server/shutdown.js", () => ({
  registerStopSignals: vi.fn(),
  setServerClose: vi.fn(),
  setTelemetryShutdown: vi.fn(),
}));
vi.mock("#lib/server/telemetry-instrumentations.js", () => ({ autoInstrumentationOptions: {} }));
vi.mock("@opentelemetry/auto-instrumentations-node", () => ({
  getNodeAutoInstrumentations: () => [],
}));
vi.mock("@opentelemetry/exporter-logs-otlp-grpc", () => ({
  OTLPLogExporter: class {
    export = exported;
    forceFlush = async () => {};
    shutdown = async () => {};
  },
}));
vi.mock("@opentelemetry/sdk-node", () => ({
  NodeSDK: class {
    constructor(options: unknown) {
      sdkOptions(options);
    }
    start() {}
    async shutdown() {}
  },
}));

describe("instrumentation.server in a production build", () => {
  const consoleMethods = { ...console };

  afterEach(() => {
    Object.assign(console, consoleMethods);
    vi.unstubAllEnvs();
  });

  it("gives the SDK one log processor, which sends its records to the OTLP exporter", async () => {
    vi.stubEnv("DEV", false);
    vi.stubEnv("OTEL_EXPORTER_OTLP_ENDPOINT", "http://collector.invalid:4317");

    await import("./instrumentation.server");
    await vi.waitFor(() => expect(sdkOptions).toHaveBeenCalledOnce(), { timeout: 10_000 });

    const { logRecordProcessors } = sdkOptions.mock.calls[0][0] as NodeSDKConfiguration;
    expect(logRecordProcessors).toHaveLength(1);
    const record = { body: "a server log line", resource: {} } as SdkLogRecord;
    logRecordProcessors![0].onEmit(record);
    await logRecordProcessors![0].forceFlush();
    expect(exported.mock.calls.map(([records]) => records)).toEqual([[record]]);
  });
});
