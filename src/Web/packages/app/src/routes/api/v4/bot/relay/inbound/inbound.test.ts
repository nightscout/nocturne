import { createHash } from "crypto";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("$app/env/private", () => ({
  ForwardedHeaders__ForwardLimit: undefined,
  ForwardedHeaders__KnownNetworks: undefined,
  ForwardedHeaders__KnownProxies: undefined,
  get INSTANCE_KEY() {
    return process.env.INSTANCE_KEY;
  },
}));
import { INSTANCE_KEY_HEADER, INSTANCE_SERVICE_HEADER } from "#lib/server/instance-key.js";

// The bot's sources, which need no build.
const paths = await vi.hoisted(async () => {
  const { createRequire } = await import("node:module");
  const { dirname, join } = await import("node:path");
  const { pathToFileURL } = await import("node:url");
  const botRoot = dirname(createRequire(import.meta.url).resolve("@nocturne/bot/package.json"));
  return {
    bot: pathToFileURL(join(botRoot, "src/index.ts")).href,
    resend: join(botRoot, "node_modules", "@resend/chat-sdk-adapter", "dist/index.js"),
  };
});
vi.mock("@nocturne/bot", () => import(/* @vite-ignore */ paths.bot));
// The real adapter's peer may not be linked here.
vi.mock(paths.resend, () => ({ createResendAdapter: () => ({ name: "resend" }) }));

const held = vi.hoisted(() => ({
  adapter: null as unknown,
  getBot: null as unknown as () => Promise<unknown>,
}));
vi.mock("#lib/server/bot/index.js", () => ({ getBot: () => held.getBot() }));

const buildUnscopedBotApiClient = vi.fn(
  (_fetch: typeof fetch, _headers?: Record<string, string>) => ({
    unscoped: true,
  })
);
const buildScopedBotApiClient = vi.fn((_fetch: typeof fetch, slug: string) => ({ scoped: slug }));
vi.mock("#lib/server/bot/api-client.js", () => ({
  buildUnscopedBotApiClient: (f: typeof fetch, h?: Record<string, string>) =>
    buildUnscopedBotApiClient(f, h),
  buildScopedBotApiClient: (f: typeof fetch, slug: string) => buildScopedBotApiClient(f, slug),
}));

const { RelayDiscordAdapter, getUnscopedApi } = await import("@nocturne/bot");
const { POST } = await import("./+server");

const INSTANCE_KEY = "s3cret-instance-key";
const DIGEST = createHash("sha256").update(INSTANCE_KEY).digest("hex");
const serviceHeaders = {
  [INSTANCE_KEY_HEADER]: DIGEST,
  [INSTANCE_SERVICE_HEADER]: "nocturne-api",
};

const INBOUND = {
  id: "0b0c7d4e-1a2b-4c3d-8e9f-001122334455",
  platform: "discord",
  interaction: "i-1",
  kind: "command",
  user: { id: "1200000000000000001", username: "alex", global_name: "Alex" },
  channel: { id: "1300000000000000001", guild_id: null, dm: true },
  command: { name: "glucose", options: {} },
};

function post(body: unknown, headers: Record<string, string>) {
  const request = new Request("http://web.internal/api/v4/bot/relay/inbound", {
    method: "POST",
    headers: { "Content-Type": "application/json", ...headers },
    body: typeof body === "string" ? body : JSON.stringify(body),
  });
  return (POST as unknown as (event: { request: Request }) => Promise<Response>)({ request });
}

describe("POST /api/v4/bot/relay/inbound", () => {
  const previousKey = process.env.INSTANCE_KEY;
  let handled: { inbound: unknown; api: unknown }[];

  beforeEach(() => {
    process.env.INSTANCE_KEY = INSTANCE_KEY;
    handled = [];
    const adapter = new RelayDiscordAdapter({
      applicationId: "1100000000000000001",
      send: vi.fn(),
    });
    vi.spyOn(adapter, "handleInbound").mockImplementation((inbound) => {
      handled.push({ inbound, api: getUnscopedApi() });
    });
    held.adapter = adapter;
    held.getBot = async () => ({ getAdapter: () => held.adapter });
    buildUnscopedBotApiClient.mockClear();
  });

  afterEach(() => {
    if (previousKey === undefined) delete process.env.INSTANCE_KEY;
    else process.env.INSTANCE_KEY = previousKey;
  });

  it.each([
    ["no instance key", {}],
    [
      "a wrong instance key",
      { [INSTANCE_KEY_HEADER]: "0".repeat(64), [INSTANCE_SERVICE_HEADER]: "nocturne-api" },
    ],
    ["no service marker", { [INSTANCE_KEY_HEADER]: DIGEST }],
  ])("refuses a request with %s", async (_label, headers) => {
    const response = await post(INBOUND, headers);

    expect(response.status).toBe(401);
    expect(handled).toEqual([]);
  });

  it("hands the interaction to the relayed Discord adapter inside an instance-key context", async () => {
    const response = await post(INBOUND, serviceHeaders);

    expect(response.status).toBe(202);
    expect(handled).toHaveLength(1);
    expect(handled[0].inbound).toMatchObject({
      interaction: "i-1",
      kind: "command",
      user: { id: "1200000000000000001", username: "alex", globalName: "Alex" },
      channel: { dm: true },
      command: { name: "glucose" },
    });
    expect(handled[0].api).toEqual({ unscoped: true });
  });

  it("builds its API client on the global fetch, without a forwarded host", async () => {
    await post(INBOUND, { ...serviceHeaders, "X-Forwarded-Host": "victim.nocturne.run" });

    expect(buildUnscopedBotApiClient).toHaveBeenCalledExactlyOnceWith(globalThis.fetch, {
      "X-Forwarded-Proto": "https",
    });
  });

  it.each([
    ["a body that is not JSON", "{"],
    ["another platform", { ...INBOUND, platform: "slack" }],
    ["no interaction", { ...INBOUND, interaction: undefined }],
    ["a user id that is not a snowflake", { ...INBOUND, user: { id: "alex", username: "alex" } }],
  ])("refuses %s", async (_label, body) => {
    const response = await post(body, serviceHeaders);

    expect(response.status).toBe(400);
    expect(handled).toEqual([]);
  });

  it("answers 409 when Discord does not go through the relay here", async () => {
    held.adapter = { name: "discord" };

    const response = await post(INBOUND, serviceHeaders);

    expect(response.status).toBe(409);
  });

  it("answers 503 while the bot is still starting", async () => {
    held.getBot = () => Promise.reject(new Error("The bot is still starting"));

    const response = await post(INBOUND, serviceHeaders);

    expect(response.status).toBe(503);
    expect(handled).toEqual([]);
  });
});
