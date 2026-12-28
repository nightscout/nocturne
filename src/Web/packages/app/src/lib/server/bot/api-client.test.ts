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

describe("buildBotApiClient getSummary", () => {
  it("returns the summary of the site as it came", async () => {
    const summary = { current: { sgv: 112, mills: 1 } };
    const getSummary = vi.fn().mockResolvedValue(summary);
    const bot = buildBotApiClient({ summary: { getSummary } } as unknown as ApiClient);
    const { signal } = new AbortController();

    expect(await bot.summary.getSummary(3, true, signal)).toBe(summary);
    expect(getSummary).toHaveBeenCalledExactlyOnceWith(3, true, signal);
  });
});
