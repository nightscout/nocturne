import {
  createServer,
  get,
  type IncomingMessage,
  type RequestListener,
  type Server,
} from "node:http";
import { randomBytes } from "node:crypto";
import type { AddressInfo } from "node:net";
import { brotliDecompressSync, gunzipSync } from "node:zlib";
import { afterEach, describe, expect, it } from "vitest";
import { compressResponse } from "../../../server-compression.js";

const PAGE = `<html>${"<p>reading</p>".repeat(500)}`;
let server: Server | undefined;

afterEach(() => {
  server?.closeAllConnections();
  server?.close();
});

async function request(handler: RequestListener, encoding = "gzip, br"): Promise<IncomingMessage> {
  const started = createServer((req, res) => compressResponse(req, res, () => handler(req, res)));
  server = started;
  await new Promise<void>((resolve) => started.listen(0, "127.0.0.1", resolve));
  const { port } = started.address() as AddressInfo;
  return new Promise((resolve, reject) => {
    get({ port, host: "127.0.0.1", headers: { "accept-encoding": encoding } }, resolve).on(
      "error",
      reject
    );
  });
}

async function body(response: IncomingMessage): Promise<Buffer> {
  const chunks: Buffer[] = [];
  for await (const chunk of response) chunks.push(chunk as Buffer);
  return Buffer.concat(chunks);
}

function page(type = "text/html", headers: Record<string, string> = {}): RequestListener {
  return (_req, res) => {
    res.writeHead(200, { "content-type": type, ...headers });
    res.end(PAGE);
  };
}

describe("compressResponse", () => {
  it("sends a document in brotli to a browser that reads it", async () => {
    const response = await request(page());

    expect(response.headers["content-encoding"]).toBe("br");
    expect(response.headers.vary).toContain("Accept-Encoding");
    expect(brotliDecompressSync(await body(response)).toString()).toBe(PAGE);
  });

  it("falls back to gzip", async () => {
    const response = await request(page("application/json"), "gzip");

    expect(response.headers["content-encoding"]).toBe("gzip");
    expect(gunzipSync(await body(response)).toString()).toBe(PAGE);
  });

  it("sends the page while the data it streams is still to come", async () => {
    let finish: (() => void) | undefined;
    const response = await request((_req, res) => {
      res.writeHead(200, { "content-type": "text/html" });
      res.write(PAGE);
      finish = () => res.end("<script></script>");
    });

    const first = await new Promise<Buffer>((resolve) => response.once("data", resolve));
    expect(first.length).toBeGreaterThan(0);
    finish?.();
    expect(brotliDecompressSync(Buffer.concat([first, await body(response)])).toString()).toBe(
      `${PAGE}<script></script>`
    );
  });

  it("keeps no listener of a chunk the client was slow to read", async () => {
    // Random bytes do not compress, so each chunk fills the compressor's buffer.
    const chunks = Array.from({ length: 40 }, () => randomBytes(64 * 1024));
    let left = 0;
    const response = await request((_req, res) => {
      res.writeHead(200, { "content-type": "application/json" });
      const remaining = [...chunks];
      let stream: NodeJS.EventEmitter | undefined;
      // As SvelteKit writes a body (`setResponse`).
      const next = () => {
        left = Math.max(left, stream?.listenerCount("drain") ?? 0);
        for (let chunk = remaining.shift(); chunk; chunk = remaining.shift()) {
          if (res.write(chunk)) continue;
          stream ??= res.on("drain", () => {});
          res.once("drain", next);
          return;
        }
        res.end();
      };
      next();
    });

    expect(brotliDecompressSync(await body(response)).equals(Buffer.concat(chunks))).toBe(true);
    expect(left).toBeGreaterThan(0);
    expect(left).toBeLessThan(4);
  });

  it("calls a listener registered before the headers once", async () => {
    let calls = 0;
    const response = await request((_req, res) => {
      res.once("drain", () => calls++);
      res.writeHead(200, { "content-type": "application/json" });
      let left = 10;
      const next = () => {
        if (left-- === 0) return res.end();
        res.write(randomBytes(64 * 1024));
        res.once("drain", next);
      };
      next();
    });

    await body(response);

    expect(calls).toBe(1);
  });

  it("leaves a part of a file as it is", async () => {
    const response = await request((_req, res) => {
      res.writeHead(206, { "content-type": "text/html", "content-range": "bytes 0-9/99" });
      res.end(PAGE);
    });

    expect(response.headers["content-encoding"]).toBeUndefined();
  });

  it.each([
    ["an asset that is already compressed", page("text/html", { "content-encoding": "gzip" })],
    ["an event stream", page("text/event-stream")],
    ["an image", page("image/png")],
  ])("leaves %s as it is", async (_name, handler) => {
    const response = await request(handler);

    expect(response.headers["content-encoding"]).not.toBe("br");
    expect((await body(response)).toString()).toBe(PAGE);
  });
});
