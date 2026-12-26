import { createRequire } from "node:module";
import type { AddressInfo } from "node:net";
import {
  getNodeAutoInstrumentations,
  type InstrumentationConfigMap,
} from "@opentelemetry/auto-instrumentations-node";
import { NodeSDK, tracing } from "@opentelemetry/sdk-node";
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from "vitest";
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

describe("the spans of a served request", () => {
  const exporter = new tracing.InMemorySpanExporter();
  let sdk: NodeSDK;

  beforeAll(() => {
    sdk = new NodeSDK({
      autoDetectResources: false,
      spanProcessors: [new tracing.SimpleSpanProcessor(exporter)],
      instrumentations: [getNodeAutoInstrumentations(autoInstrumentationOptions)],
      metricReaders: [],
      logRecordProcessors: [],
    });
    sdk.start();
  });
  afterEach(() => exporter.reset());
  afterAll(() => sdk.shutdown());

  /** What a collector receives for one request with `headers` to `path`: a client and a server span. */
  async function spansOf(path: string, headers: Record<string, string>): Promise<string> {
    // The instrumentation patches the module as it is required.
    const http = createRequire(import.meta.url)("node:http") as typeof import("node:http");
    const server = http.createServer((_, response) => void response.end());
    await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
    const { port } = server.address() as AddressInfo;
    await new Promise<void>((resolve, reject) => {
      http
        .get({ host: "127.0.0.1", port, path, headers }, (response) => {
          response.resume().on("end", resolve);
        })
        .on("error", reject);
    });
    await new Promise((resolve) => server.close(resolve));
    const spans = exporter.getFinishedSpans();
    expect(spans).toHaveLength(2);
    return JSON.stringify(spans.map(({ name, attributes }) => ({ name, attributes })));
  }

  it.each<Record<string, string>>([
    { host: "secret-1.share.example.com" },
    { host: "web:5173", "x-forwarded-host": "secret-1.share.example.com" },
    { host: "web:5173", forwarded: "host=secret-1.share.example.com;proto=https" },
  ])("hold no token of a share host or of a link: %o", async (headers) => {
    const spans = await spansOf("/clock/secret-1?token=secret-1&days=7", headers);

    expect(spans).not.toContain("secret-1");
    expect(spans).toContain("{token}.share.example.com");
    expect(spans).toContain("/clock/{id}?token={token}&days=7");
  });
});
