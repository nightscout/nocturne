import { createHmac } from "crypto";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

// The tests set process.env per case; the getter reads it at each access.
vi.mock("$app/env/private", () => ({
  get INSTANCE_KEY() {
    return process.env.INSTANCE_KEY;
  },
  get ForwardedHeaders__ForwardLimit() {
    return process.env.ForwardedHeaders__ForwardLimit;
  },
  get ForwardedHeaders__KnownProxies() {
    return process.env.ForwardedHeaders__KnownProxies;
  },
  get ForwardedHeaders__KnownNetworks() {
    return process.env.ForwardedHeaders__KnownNetworks;
  },
}));
import {
  CLIENT_IP_HEADER,
  CLIENT_IP_SIGNATURE_HEADER,
  clientAddressHeaders,
  getClientAddress,
} from "./client-address";

const INSTANCE_KEY = "s3cret-instance-key";
const SOCKET_ADDRESS = "10.0.1.7";

function event(headers: Record<string, string> = {}) {
  return {
    request: new Request("http://web.internal/guest", { headers }),
    getClientAddress: () => SOCKET_ADDRESS,
  };
}

describe("clientAddressHeaders", () => {
  const previous = process.env.INSTANCE_KEY;

  beforeEach(() => {
    process.env.INSTANCE_KEY = INSTANCE_KEY;
  });

  afterEach(() => {
    if (previous === undefined) delete process.env.INSTANCE_KEY;
    else process.env.INSTANCE_KEY = previous;
  });

  it("names the browser the gateway forwarded, signed with the instance key", () => {
    const headers = clientAddressHeaders(event({ "X-Forwarded-For": "203.0.113.4" }));

    expect(headers[CLIENT_IP_HEADER]).toBe("203.0.113.4");
    expect(headers[CLIENT_IP_SIGNATURE_HEADER]).toBe(
      createHmac("sha256", INSTANCE_KEY).update("203.0.113.4").digest("hex")
    );
  });

  it("takes the entry the nearest hop wrote, not the one a caller can choose", () => {
    expect(getClientAddress(event({ "X-Forwarded-For": "6.6.6.6, 203.0.113.4" }))).toBe(
      "203.0.113.4"
    );
  });

  it("does not sign an address a caller prepended to the edge's entry", () => {
    const headers = clientAddressHeaders(event({ "X-Forwarded-For": "6.6.6.6, 203.0.113.4" }));

    expect(headers[CLIENT_IP_HEADER]).toBe("203.0.113.4");
    expect(headers[CLIENT_IP_SIGNATURE_HEADER]).toBe(
      createHmac("sha256", INSTANCE_KEY).update("203.0.113.4").digest("hex")
    );
  });

  it.each([
    ["2", "6.6.6.6, 203.0.113.4, 198.51.100.9", "203.0.113.4"],
    ["2", "203.0.113.4", "203.0.113.4"],
    ["3", "203.0.113.4, 198.51.100.9", "203.0.113.4"],
    ["", "6.6.6.6, 203.0.113.4", "203.0.113.4"],
    ["0", "6.6.6.6, 203.0.113.4", "203.0.113.4"],
    ["two", "6.6.6.6, 203.0.113.4", "203.0.113.4"],
  ])("counts %j trusted hops from the right of %j", (limit, forwarded, client) => {
    vi.stubEnv("ForwardedHeaders__ForwardLimit", limit);

    expect(getClientAddress(event({ "X-Forwarded-For": forwarded }))).toBe(client);
    vi.unstubAllEnvs();
  });

  it.each([
    ["10.0.1.7", "", "6.6.6.6, 203.0.113.4", "203.0.113.4"],
    ["10.0.1.7,198.51.100.9", "", "203.0.113.4, 198.51.100.9", "203.0.113.4"],
    ["10.0.1.7", "198.51.100.0/24", "6.6.6.6, 203.0.113.4, 198.51.100.9", "203.0.113.4"],
    ["", "10.0.0.0/8, 2001:db8::/32", "203.0.113.4, 2001:db8::1", "203.0.113.4"],
    ["198.51.100.9", "", "203.0.113.4", SOCKET_ADDRESS],
    ["proxy", "10.0.0.0/99", "203.0.113.4", SOCKET_ADDRESS],
  ])(
    "stops at the first hop that proxies %j and networks %j do not name in %j",
    (proxies, networks, forwarded, client) => {
      vi.stubEnv("ForwardedHeaders__ForwardLimit", "2");
      vi.stubEnv("ForwardedHeaders__KnownProxies", proxies);
      vi.stubEnv("ForwardedHeaders__KnownNetworks", networks);

      expect(getClientAddress(event({ "X-Forwarded-For": forwarded }))).toBe(client);
      vi.unstubAllEnvs();
    }
  );

  it("knows a declared IPv4 peer that a dual-stack socket reports", () => {
    vi.stubEnv("ForwardedHeaders__KnownProxies", "10.0.1.7");
    const mapped = {
      ...event({ "X-Forwarded-For": "203.0.113.4" }),
      getClientAddress: () => "::ffff:10.0.1.7",
    };

    expect(getClientAddress(mapped)).toBe("203.0.113.4");
    vi.unstubAllEnvs();
  });

  it("falls back to the connection's peer", () => {
    expect(clientAddressHeaders(event())[CLIENT_IP_HEADER]).toBe(SOCKET_ADDRESS);
  });

  it("sends nothing it cannot sign", () => {
    delete process.env.INSTANCE_KEY;

    expect(clientAddressHeaders(event({ "X-Forwarded-For": "203.0.113.4" }))).toEqual({});
  });

  it("sends nothing when there is no client, as while prerendering", () => {
    const prerender = {
      request: new Request("http://web.internal/guest"),
      getClientAddress: () => {
        throw new Error("Cannot read clientAddress on a prerendered page");
      },
    };

    expect(clientAddressHeaders(prerender)).toEqual({});
  });
});
