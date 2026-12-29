import { describe, expect, it, vi } from "vitest";
import type { ApiClient } from "#lib/api/index.js";
import { AlertAcknowledgementOutcome } from "@nocturne/api-client";

vi.mock("#lib/server/api-client-factory.js", () => ({
  createServerApiClient: vi.fn(),
  getApiBaseUrl: vi.fn(),
}));
vi.mock("#lib/server/instance-key.js", () => ({ getHashedInstanceKey: vi.fn() }));

const { buildBotApiClient } = await import("./api-client");

const LINK = "44444444-4444-4444-4444-444444444444";
const EXCURSION = "33333333-3333-3333-3333-333333333333";

function adapterOver(
  outcome: AlertAcknowledgementOutcome | undefined,
  extra: { acknowledgedBy?: string; alreadyAcknowledged?: boolean } = {}
) {
  const acknowledgeAsLinkedMember = vi.fn().mockResolvedValue({ outcome, ...extra });
  const acknowledge = vi.fn();
  const acknowledgeExcursion = vi.fn();
  const api = {
    chatIdentityDirectory: { acknowledgeAsLinkedMember },
    alerts: { acknowledge, acknowledgeExcursion },
  } as unknown as ApiClient;
  return {
    bot: buildBotApiClient(api),
    acknowledgeAsLinkedMember,
    acknowledge,
    acknowledgeExcursion,
  };
}

const request = (excursionId: string | undefined) => ({
  platform: "discord",
  platformUserId: "chat-user-1",
  excursionId,
  acknowledgedBy: "Sam Tester",
});

describe("buildBotApiClient getLinkDisplay", () => {
  it("asks for the display of the chat account's link", async () => {
    const display = { glucoseUnits: "Mmol", timeZone: "America/New_York" };
    const getLinkDisplay = vi.fn().mockResolvedValue(display);
    const bot = buildBotApiClient({
      chatIdentityDirectory: { getLinkDisplay },
    } as unknown as ApiClient);

    await expect(bot.directory.getLinkDisplay(LINK, "discord", "chat-user-1", true)).resolves.toBe(
      display
    );
    expect(getLinkDisplay).toHaveBeenCalledExactlyOnceWith(
      LINK,
      "discord",
      "chat-user-1",
      true,
      undefined
    );
  });
});

describe("buildBotApiClient acknowledgeAsLinkedMember", () => {
  it.each([
    [AlertAcknowledgementOutcome.Muted, "muted"],
    [AlertAcknowledgementOutcome.Closed, "closed"],
  ])("acknowledges through the linked member and reports %s", async (wire, expected) => {
    const { bot, acknowledgeAsLinkedMember, acknowledge, acknowledgeExcursion } = adapterOver(wire);

    await expect(bot.alerts.acknowledgeAsLinkedMember(LINK, request(EXCURSION))).resolves.toEqual({
      outcome: expected,
    });

    expect(acknowledgeAsLinkedMember).toHaveBeenCalledExactlyOnceWith(
      LINK,
      request(EXCURSION),
      undefined
    );
    expect(acknowledge).not.toHaveBeenCalled();
    expect(acknowledgeExcursion).not.toHaveBeenCalled();
  });

  it("passes through who the API recorded as acknowledging", async () => {
    const { bot } = adapterOver(AlertAcknowledgementOutcome.Acknowledged, {
      acknowledgedBy: "Alex Owner",
      alreadyAcknowledged: true,
    });

    await expect(bot.alerts.acknowledgeAsLinkedMember(LINK, request(EXCURSION))).resolves.toEqual({
      outcome: "acknowledged",
      acknowledgedBy: "Alex Owner",
      alreadyAcknowledged: true,
    });
  });

  it("sends no excursion for a request addressing the whole tenant", async () => {
    const { bot, acknowledgeAsLinkedMember } = adapterOver(AlertAcknowledgementOutcome.Muted);

    await bot.alerts.acknowledgeAsLinkedMember(LINK, request(undefined));

    expect(acknowledgeAsLinkedMember).toHaveBeenCalledExactlyOnceWith(
      LINK,
      request(undefined),
      undefined
    );
  });

  it("fails rather than guess when the response carries no outcome", async () => {
    const { bot } = adapterOver(undefined);

    await expect(bot.alerts.acknowledgeAsLinkedMember(LINK, request(EXCURSION))).rejects.toThrow(
      "Acknowledge response carried no outcome"
    );
  });
});

describe("buildBotApiClient reads as the linked member", () => {
  const account = { platform: "discord", platformUserId: "chat-user-1" };
  const over = (read: () => Promise<unknown>) =>
    buildBotApiClient({
      chatIdentityDirectory: {
        getGlucoseAsLinkedMember: read,
        getActiveAlertsAsLinkedMember: read,
      },
    } as unknown as ApiClient);

  it("asks for the link and the chat account, and returns what the API gives", async () => {
    const reading = { sgv: 112, mills: 1 };
    const read = vi.fn().mockResolvedValue({ reading });

    await expect(over(read).sensorGlucose.getLatestAsLinkedMember(LINK, account)).resolves.toEqual({
      permitted: true,
      data: reading,
    });
    expect(read).toHaveBeenCalledExactlyOnceWith(LINK, "discord", "chat-user-1", undefined);
  });

  it("reads no reading and no alerts as none", async () => {
    await expect(
      over(async () => ({})).sensorGlucose.getLatestAsLinkedMember(LINK, account)
    ).resolves.toEqual({ permitted: true, data: null });
    await expect(
      over(async () => null).alerts.getActiveAsLinkedMember(LINK, account)
    ).resolves.toEqual({ permitted: true, data: [] });
  });

  it("reads a 403 as not permitted, and fails on anything else", async () => {
    const refused = over(() => Promise.reject(Object.assign(new Error("no"), { status: 403 })));
    const broken = over(() => Promise.reject(Object.assign(new Error("down"), { status: 503 })));

    await expect(refused.sensorGlucose.getLatestAsLinkedMember(LINK, account)).resolves.toEqual({
      permitted: false,
    });
    await expect(refused.alerts.getActiveAsLinkedMember(LINK, account)).resolves.toEqual({
      permitted: false,
    });
    await expect(broken.alerts.getActiveAsLinkedMember(LINK, account)).rejects.toThrow("down");
  });
});
