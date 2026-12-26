import { request } from "node:http";
import { beforeAll, describe, expect, it } from "vitest";
import { env } from "../helpers/env.ts";
import { eventually } from "../helpers/http.ts";

interface RawResponse {
  status: number;
  body: string;
}

function rawGet(path: string): Promise<RawResponse> {
  return new Promise((resolve, reject) => {
    const req = request(
      {
        hostname: "127.0.0.1",
        port: env.routesCaddyPort,
        method: "GET",
        path,
      },
      (res) => {
        const chunks: Buffer[] = [];
        res.on("data", (chunk: Buffer) => chunks.push(chunk));
        res.on("end", () => resolve({ status: res.statusCode ?? 0, body: Buffer.concat(chunks).toString("utf8") }));
      },
    );
    req.on("error", reject);
    req.end();
  });
}

describe("generated Home Assistant Caddy routes", () => {
  beforeAll(async () => {
    await eventually(async () => {
      try {
        return await rawGet("/");
      } catch {
        return undefined;
      }
    }, { what: "the Caddy route test edge" });
  });

  it("does not expose the internal TLS authorization endpoint through an encoded traversal", async () => {
    const response = await rawGet(
      `/api/v1/%2e%2e/v4/platform/tls-authorize?domain=${encodeURIComponent(env.baseDomain)}`,
    );

    expect(response.status).not.toBe(200);
    expect(response.status).toBe(404);
  });
});
