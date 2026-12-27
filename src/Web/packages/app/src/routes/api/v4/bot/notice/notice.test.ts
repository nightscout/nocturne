import { createHash } from "crypto";
import { beforeEach, describe, expect, it, vi } from "vitest";

const INSTANCE_KEY = "s3cret-instance-key";

vi.mock("$app/env/private", () => ({ INSTANCE_KEY: "s3cret-instance-key" }));
import { INSTANCE_KEY_HEADER, INSTANCE_SERVICE_HEADER } from "#lib/server/instance-key.js";

const handleRelayNotice = vi.fn((_event: unknown, _api: unknown) => Promise.resolve());

vi.mock("#lib/server/bot/index.js", () => ({
  handleRelayNotice: (event: unknown, api: unknown) => handleRelayNotice(event, api),
}));
vi.mock("#lib/server/bot/api-client.js", () => ({
  buildScopedBotApiClient: (_fetch: typeof fetch, tenantSlug: string) => ({ tenantSlug }),
}));

const { POST } = await import("./+server");

const NOTICE = {
  deliveryId: "8ba6dd4d-5f0d-4a0d-9a58-6a4e4bd2c111",
  channelType: "resend_email",
  destination: "alerts@example.org",
  tenantSlug: "acme",
  kind: "relay_stopped",
  site: "Alex at home",
  since: "2026-12-25T08:01:00Z",
};

const trusted = {
  [INSTANCE_KEY_HEADER]: createHash("sha256").update(INSTANCE_KEY).digest("hex"),
  [INSTANCE_SERVICE_HEADER]: "nocturne-api",
};

const post = (body: unknown, headers: Record<string, string> = trusted) =>
  (POST as unknown as (event: { request: Request }) => Promise<Response>)({
    request: new Request("https://acme.nocturne.run/api/v4/bot/notice", {
      method: "POST",
      headers,
      body: JSON.stringify(body),
    }),
  });

describe("POST /api/v4/bot/notice", () => {
  beforeEach(() => handleRelayNotice.mockClear());

  it("takes a notice from the API and sends it for the tenant in the body", async () => {
    const sent = { ...NOTICE, timeZone: "America/New_York", timeFormat: "24" };
    expect((await post(sent)).status).toBe(202);
    expect(handleRelayNotice).toHaveBeenCalledExactlyOnceWith(
      { ...NOTICE, clock: { timeZone: "America/New_York", hourCycle: "h23" } },
      { tenantSlug: "acme" }
    );
  });

  it("refuses a caller without the instance key", async () => {
    expect((await post(NOTICE, {})).status).toBe(401);
    expect(handleRelayNotice).not.toHaveBeenCalled();
  });

  it.each([
    ["a body that is no notice", { ...NOTICE, kind: "fire" }],
    ["a slug that would reach another host", { ...NOTICE, tenantSlug: "sometoken.share" }],
  ])("refuses %s", async (_, body) => {
    expect((await post(body)).status).toBe(400);
    expect(handleRelayNotice).not.toHaveBeenCalled();
  });
});
