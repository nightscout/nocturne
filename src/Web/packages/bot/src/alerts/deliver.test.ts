import { afterEach, describe, it, expect, vi, beforeEach } from "vitest";
import type { Chat } from "chat";
import { WhatsAppApiError } from "@chat-adapter/whatsapp";
import { NocturneWhatsAppAdapter } from "../adapters/nocturne-whatsapp.js";
import { RelayDiscordError } from "../adapters/relay-discord.js";
import { WINDOW_CLOSED_REASON, WhatsAppWindow } from "../whatsapp/window.js";
import { AlertDeliveryHandler } from "./deliver.js";
import { parseChatAlertDispatch } from "./parse-dispatch.js";
import type { ChatAlertDispatch, BotApiClient } from "../types.js";
import { cardButtons, cardTexts } from "../cards/card.test-utils.js";
import { ChatSendFailure, MissingTherapySetting, RelayNoticeKind } from "@nocturne/api-client";
import { encodeActionValue } from "../lib/action-value.js";
import { currentAlertAccent } from "../lib/severity.js";
import { MarkFailedRequestSchema } from "@nocturne/api-client/schemas";
import { isAlertSend } from "../lib/alert-send.js";
import { createMemoryState, type MemoryStateAdapter } from "@chat-adapter/state-memory";

const logged: unknown[][] = [];

vi.mock("../lib/logger.js", () => {
  const write = (...line: unknown[]) => void logged.push(line);
  return { createLogger: () => ({ info: write, warn: write, error: write, debug: write }) };
});

/** Every line logged, with the message and the stack of each error in it. */
const loggedText = () =>
  logged.flat().map((part) => (part instanceof Error ? `${part.stack}` : JSON.stringify(part)));

const buttonValue = (node: unknown, id: string) =>
  cardButtons(node).find((b) => b.id === id)?.value;

const ADAPTERS_WITH_DM = ["discord", "slack", "telegram", "whatsapp", "resend"];

let state: MemoryStateAdapter;

beforeEach(async () => {
  logged.length = 0;
  state = createMemoryState();
  await state.connect();
});

const TENANT = "11111111-1111-1111-1111-111111111111";
const EXCURSION = "33333333-3333-3333-3333-333333333333";

function createBot(options: { adaptersWithDm?: string[] } = {}) {
  const withDm = options.adaptersWithDm ?? ADAPTERS_WITH_DM;

  const post = vi.fn().mockResolvedValue({ id: "platform-message-1" });
  const openDM = vi.fn(async (userId: string) => `thread-for-${userId}`);
  const channel = vi.fn(() => ({ post }));
  const thread = vi.fn((id: string) => ({ id, post }));
  const getAdapter = vi.fn((name: string) =>
    withDm.includes(name) ? { name, openDM } : undefined
  );

  const bot = { channel, thread, getAdapter, getState: () => state } as unknown as Chat;
  return { bot, channel, thread, getAdapter, openDM, post };
}

function createApi() {
  const markDelivered = vi.fn().mockResolvedValue(undefined);
  const markFailed = vi.fn().mockResolvedValue(undefined);
  const api = {
    alerts: { markDelivered, markFailed },
  } as unknown as BotApiClient;
  return { api, markDelivered, markFailed };
}

function createEvent(channelType: string, destination: string): ChatAlertDispatch {
  return {
    deliveryId: "delivery-1",
    channelType,
    destination,
    tenantSlug: "acme",
    payload: {
      tenantId: TENANT,
      excursionId: EXCURSION,
      ruleName: "Urgent low",
      subjectName: "Alex",
      glucoseValue: 54,
      trend: "SingleDown",
      trendRate: -1.4,
      readingTimestamp: "2026-01-01T00:00:00.000Z",
      severity: "critical",
    } as ChatAlertDispatch["payload"],
    recipient: { canSetTherapy: false, canChangeRule: false, hasFullAccess: false },
  };
}

describe("AlertDeliveryHandler adapter routing", () => {
  let bits: ReturnType<typeof createBot>;
  let apiBits: ReturnType<typeof createApi>;
  let handler: AlertDeliveryHandler;

  beforeEach(() => {
    bits = createBot();
    apiBits = createApi();
    handler = new AlertDeliveryHandler(bits.bot, apiBits.api);
  });

  describe("channel-addressed types", () => {
    const cases: Array<[channelType: string, destination: string, addressed: string]> = [
      ["discord_channel", "123456789012345678", "discord:123456789012345678"],
      ["slack_channel", "C01234ABCDE", "slack:C01234ABCDE"],
      ["telegram_group", "-1001234567890", "telegram:-1001234567890"],
    ];

    it.each(cases)(
      "%s addresses the channel with the adapter prefix",
      async (channelType, destination, addressed) => {
        await handler.deliver(createEvent(channelType, destination));

        expect(bits.channel).toHaveBeenCalledExactlyOnceWith(addressed);
        expect(bits.openDM).not.toHaveBeenCalled();
        expect(bits.thread).not.toHaveBeenCalled();
        expect(apiBits.markDelivered).toHaveBeenCalledExactlyOnceWith("delivery-1", {
          platformMessageId: "platform-message-1",
        });
        expect(apiBits.markFailed).not.toHaveBeenCalled();
      }
    );

    it.each(cases)(
      "%s never passes the bare destination to channel()",
      async (channelType, destination) => {
        await handler.deliver(createEvent(channelType, destination));

        expect(bits.channel).not.toHaveBeenCalledWith(destination);
      }
    );
  });

  describe("DM-addressed types", () => {
    const cases: Array<[channelType: string, destination: string, adapter: string]> = [
      ["discord_dm", "123456789012345678", "discord"],
      ["slack_dm", "U01234ABCDE", "slack"],
      ["telegram_dm", "123456789", "telegram"],
      ["whatsapp_dm", "+61400000000", "whatsapp"],
      ["resend_email", "alex@example.com", "resend"],
    ];

    it.each(cases)(
      "%s opens a DM through the adapter selected by channel type",
      async (channelType, destination, adapter) => {
        await handler.deliver(createEvent(channelType, destination));

        expect(new Set(bits.getAdapter.mock.calls.map(([name]) => name))).toEqual(
          new Set([adapter])
        );
        expect(bits.openDM).toHaveBeenCalledExactlyOnceWith(destination);
        expect(bits.thread).toHaveBeenCalledExactlyOnceWith(`thread-for-${destination}`);
        expect(bits.channel).not.toHaveBeenCalled();
        expect(apiBits.markDelivered).toHaveBeenCalledExactlyOnceWith("delivery-1", {
          platformMessageId: "platform-message-1",
        });
      }
    );
  });

  it("routes numeric destinations by channel type, not by ID format", async () => {
    const numeric = "123456789012345678";

    await handler.deliver(createEvent("discord_dm", numeric));
    await handler.deliver(createEvent("telegram_dm", numeric));

    expect(bits.getAdapter.mock.calls).toEqual([["discord"], ["telegram"]]);
  });

  it("fails the delivery when no adapter serves the channel type", async () => {
    await handler.deliver(createEvent("carrier_pigeon", "somewhere"));

    expect(bits.channel).not.toHaveBeenCalled();
    expect(bits.getAdapter).not.toHaveBeenCalled();
    expect(apiBits.markDelivered).not.toHaveBeenCalled();
    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: "No chat adapter delivers 'carrier_pigeon'",
      failure: ChatSendFailure.NotSent,
    });
  });

  it("fails the delivery when the DM adapter is not configured", async () => {
    const unconfigured = createBot({ adaptersWithDm: ["discord"] });
    const handlerWithout = new AlertDeliveryHandler(unconfigured.bot, apiBits.api);

    await handlerWithout.deliver(createEvent("resend_email", "alex@example.com"));

    expect(unconfigured.thread).not.toHaveBeenCalled();
    expect(apiBits.markDelivered).not.toHaveBeenCalled();
    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: "Adapter 'resend' cannot open a direct message",
      failure: ChatSendFailure.NotSent,
    });
  });
});

describe("AlertDeliveryHandler and a missing therapy setting", () => {
  it.each([
    [true, " Set the insulin sensitivity in the therapy profile."],
    [false, ""],
  ])(
    "gives the instruction only to a recipient who can set it: %s",
    async (canSetTherapy, instruction) => {
      const bits = createBot();
      const event = createEvent("discord_dm", "123456789012345678");

      await new AlertDeliveryHandler(bits.bot, createApi().api).deliver({
        ...event,
        payload: {
          ...event.payload,
          kind: "forecast_off",
          missingSetting: MissingTherapySetting.Sensitivity,
        },
        recipient: {
          canSetTherapy,
          canChangeRule: false,
          hasFullAccess: false,
          profileSource: "Entered",
        },
      });

      expect(cardTexts(bits.post.mock.calls[0]?.[0])).toEqual([
        `This rule uses the glucose forecast. Forecast off: no insulin sensitivity set.${instruction}`,
      ]);
    }
  );
});

describe("AlertDeliveryHandler and a rule that cannot run", () => {
  it.each([
    [true, " Open the rule, check its settings, and save it."],
    [false, ""],
  ])(
    "gives the instruction only to a recipient who can change the rule: %s",
    async (canChangeRule, instruction) => {
      const bits = createBot();
      const event = createEvent("discord_dm", "123456789012345678");

      await new AlertDeliveryHandler(bits.bot, createApi().api).deliver({
        ...event,
        payload: { ...event.payload, kind: "unevaluable" },
        recipient: { canSetTherapy: false, canChangeRule, hasFullAccess: false },
      });

      expect(cardTexts(bits.post.mock.calls[0]?.[0])).toEqual([
        `This rule cannot run as set, so it sends no alerts.${instruction}`,
      ]);
    }
  );
});

describe("AlertDeliveryHandler and a dispatch from a newer API", () => {
  it("delivers a payload with a field and enum members this build does not know", async () => {
    const bits = createBot();
    const apiBits = createApi();
    const known = createEvent("discord_channel", "123456789012345678");
    const event = parseChatAlertDispatch(
      JSON.parse(
        JSON.stringify({
          ...known,
          sentBy: "a later API",
          payload: {
            ...known.payload,
            kind: "forecast",
            severity: "catastrophic",
            forecastCurve: [{ offsetMinutes: 30, value: 48 }],
          },
        })
      )
    );
    expect(event).toBeDefined();

    await new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(event!);

    expect(bits.channel).toHaveBeenCalledExactlyOnceWith("discord:123456789012345678");
    expect(buttonValue(bits.post.mock.calls[0]?.[0], "ack_alert")).toBe(
      encodeActionValue({ tenantId: TENANT, excursionId: EXCURSION })
    );
    expect(apiBits.markDelivered).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      platformMessageId: "platform-message-1",
    });
    expect(apiBits.markFailed).not.toHaveBeenCalled();
  });
});

describe("AlertDeliveryHandler card actions", () => {
  it("addresses the ack_alert button at the tenant and the excursion", async () => {
    const bits = createBot();
    const apiBits = createApi();

    await new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(
      createEvent("discord_dm", "123456789012345678")
    );

    expect(buttonValue(bits.post.mock.calls[0]?.[0], "ack_alert")).toBe(
      encodeActionValue({ tenantId: TENANT, excursionId: EXCURSION })
    );
  });

  it("delivers no button the bot cannot act on", async () => {
    const bits = createBot();
    const apiBits = createApi();

    await new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(
      createEvent("discord_dm", "123456789012345678")
    );

    expect(cardButtons(bits.post.mock.calls[0]?.[0]).map((b) => b.id)).toEqual(["ack_alert"]);
  });
});

describe("AlertDeliveryHandler outcome reporting", () => {
  it("reports an undefined platform message id when the post returns nothing", async () => {
    const bits = createBot();
    bits.post.mockResolvedValue(undefined);
    const apiBits = createApi();

    await new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(
      createEvent("slack_channel", "C01234ABCDE")
    );

    expect(apiBits.markDelivered).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      platformMessageId: undefined,
    });
  });

  it("fails the delivery when the post rejects", async () => {
    const bits = createBot();
    bits.post.mockRejectedValue(new Error("channel_not_found"));
    const apiBits = createApi();

    await new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(
      createEvent("slack_channel", "C01234ABCDE")
    );

    expect(apiBits.markDelivered).not.toHaveBeenCalled();
    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: "channel_not_found",
      failure: ChatSendFailure.Unknown,
    });
  });

  it.each([
    ["resend_email", "s3cret@mail.example"],
    ["telegram_group", "-1009988776655"],
    ["whatsapp_dm", "+15550001111"],
  ])("logs and reports no part of where a %s alert goes", async (channelType, destination) => {
    const quoted = new Error(`No chat ${destination.replace("+", "")} at ${destination}`);
    const bits = createBot();
    bits.post.mockRejectedValueOnce(quoted).mockRejectedValueOnce(quoted);
    const { api, markFailed, markDelivered } = createApi();
    const handler = new AlertDeliveryHandler(bits.bot, api);

    await handler.deliver(createEvent(channelType, destination));
    await handler.deliverNotice({
      deliveryId: "delivery-2",
      channelType,
      destination,
      kind: RelayNoticeKind.RelayStopped,
      site: "acme",
      since: "2026-01-01T00:00:00Z",
      tenantSlug: "acme",
      clock: {},
    });
    await handler.deliver(createEvent(channelType, destination));

    expect(markFailed).toHaveBeenCalledTimes(2);
    expect(markDelivered).toHaveBeenCalledOnce();
    const written = [...loggedText(), JSON.stringify(markFailed.mock.calls)].join("\n");
    expect(written).toContain("No chat (destination) at");
    expect(written).toContain("Alert delivered via");
    expect(written).not.toContain(destination.replace("+", ""));
  });

  it("tells the API the relay failed the send, so the alert falls back", async () => {
    const bits = createBot();
    bits.post.mockRejectedValue(
      new RelayDiscordError({ ok: false, error: "discord_unavailable", relayFault: true })
    );
    const apiBits = createApi();

    await new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(
      createEvent("discord_dm", "123456789012345678")
    );

    expect(apiBits.markDelivered).not.toHaveBeenCalled();
    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: expect.stringContaining("discord_unavailable"),
      failure: ChatSendFailure.Unknown,
      relayError: "discord_unavailable",
      relayFault: true,
    });
  });

  it("sends the card as an alert, which Nocturne Relay puts ahead of other messages", async () => {
    const bits = createBot();
    let sentAsAlert: boolean | undefined;
    bits.post.mockImplementation(async () => {
      sentAsAlert = isAlertSend();
      return { id: "platform-message-1" };
    });

    await new AlertDeliveryHandler(bits.bot, createApi().api).deliver(
      createEvent("discord_dm", "123456789012345678")
    );

    expect(sentAsAlert).toBe(true);
    expect(isAlertSend()).toBe(false);
  });

  it("cuts a long reason to what the API accepts, so the failure is still recorded", async () => {
    const bits = createBot();
    bits.post.mockRejectedValue(new Error("x".repeat(20_000)));
    const apiBits = createApi();

    await new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(
      createEvent("slack_channel", "C01234ABCDE")
    );

    const report = apiBits.markFailed.mock.calls[0]?.[1];
    expect(report.error).toMatch(/^x+$/);
    expect(MarkFailedRequestSchema.safeParse(report).success).toBe(true);
  });

  it("does not call a refusal by the destination the relay's fault", async () => {
    const bits = createBot();
    bits.post.mockRejectedValue(
      new RelayDiscordError({
        ok: false,
        error: "discord_refused",
        status: 403,
        code: 50007,
        relayFault: false,
      })
    );
    const apiBits = createApi();

    await new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(
      createEvent("discord_dm", "123456789012345678")
    );

    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: expect.stringContaining("discord_refused"),
      failure: ChatSendFailure.Refused,
      relayError: "discord_refused",
    });
    expect(apiBits.markFailed.mock.calls[0]?.[1]).not.toHaveProperty("relayFault");
  });

  it("names an account the relay holds no link for, and how the person links it again", async () => {
    const bits = createBot();
    bits.post.mockRejectedValue(
      new RelayDiscordError({ ok: false, error: "not_linked", relayFault: false })
    );
    const apiBits = createApi();

    await new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(
      createEvent("discord_dm", "123456789012345678")
    );

    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: expect.stringContaining("must run /connect"),
      failure: ChatSendFailure.Refused,
      relayError: "not_linked",
    });
  });

  it("stringifies a non-Error rejection", async () => {
    const bits = createBot();
    bits.post.mockRejectedValue("rate limited");
    const apiBits = createApi();

    await new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(
      createEvent("slack_channel", "C01234ABCDE")
    );

    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: "rate limited",
      failure: ChatSendFailure.Unknown,
    });
  });

  it("swallows a failure-reporting error", async () => {
    const bits = createBot();
    bits.post.mockRejectedValue(new Error("channel_not_found"));
    const apiBits = createApi();
    apiBits.markFailed.mockRejectedValue(new Error("api unreachable"));

    vi.useFakeTimers();
    try {
      const delivered = new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(
        createEvent("slack_channel", "C01234ABCDE")
      );
      await vi.runAllTimersAsync();
      await expect(delivered).resolves.toBeUndefined();
    } finally {
      vi.useRealTimers();
    }
  });
});

describe("AlertDeliveryHandler severity accent", () => {
  /** The adapters read the colour off this scope; see `../lib/severity.ts`. */
  const accentSeenByAdapter = async (channelType: string, severity: unknown) => {
    const bits = createBot();
    let seen: unknown;
    bits.post.mockImplementation(async () => {
      seen = currentAlertAccent();
      return { id: "platform-message-1" };
    });

    const event = createEvent(channelType, "C01234ABCDE");
    // Assigned rather than passed so an absent severity stays absent.
    (event.payload as { severity?: unknown }).severity = severity;

    await new AlertDeliveryHandler(bits.bot, createApi().api).deliver(event);

    return seen;
  };

  it("carries the alert's colour to the adapter that posts it", async () => {
    expect(await accentSeenByAdapter("slack_channel", "critical")).toEqual({
      hex: "#e7000b",
      rgb: 0xe7000b,
    });
    expect(await accentSeenByAdapter("slack_channel", "warning")).toEqual({
      hex: "#f54900",
      rgb: 0xf54900,
    });
  });

  it("closes the accent once the post is done", async () => {
    const bits = createBot();
    const apiBits = createApi();
    let duringMarkDelivered: unknown = "not called";
    apiBits.markDelivered.mockImplementation(async () => {
      duringMarkDelivered = currentAlertAccent();
    });

    await new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(
      createEvent("slack_channel", "C01234ABCDE")
    );

    expect(duringMarkDelivered).toBeUndefined();
  });

  it("opens no accent for a severity it does not recognise", async () => {
    expect(await accentSeenByAdapter("slack_channel", "meltdown")).toBeUndefined();
    expect(await accentSeenByAdapter("slack_channel", undefined)).toBeUndefined();
  });

  it("delivers on the colourless platforms exactly as before", async () => {
    for (const [channelType, destination] of [
      ["telegram_dm", "12345"],
      ["whatsapp_dm", "+15551234567"],
      ["resend_email", "carer@example.com"],
    ]) {
      const bits = createBot();
      const apiBits = createApi();

      await new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(
        createEvent(channelType!, destination!)
      );

      expect(bits.post).toHaveBeenCalledOnce();
      expect(apiBits.markDelivered).toHaveBeenCalledExactlyOnceWith("delivery-1", {
        platformMessageId: "platform-message-1",
      });
      expect(apiBits.markFailed).not.toHaveBeenCalled();
    }
  });
});

describe("AlertDeliveryHandler when the API does not answer", () => {
  beforeEach(() => void vi.useFakeTimers());
  afterEach(() => void vi.useRealTimers());

  it.each([
    ["slack_channel", "C1"],
    ["discord_dm", "42"],
    ["whatsapp_dm", "61400000000"],
  ])(
    "never reports a card that %s took as failed, and reports it delivered once the API is back",
    async (type, to) => {
      const bits = createBot();
      const apiBits = createApi();
      apiBits.markDelivered.mockRejectedValueOnce(new Error("API restarting"));

      const delivered = new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(
        createEvent(type, to)
      );
      await vi.runAllTimersAsync();
      await delivered;

      expect(bits.post).toHaveBeenCalledOnce();
      expect(apiBits.markFailed).not.toHaveBeenCalled();
      expect(apiBits.markDelivered).toHaveBeenCalledTimes(2);
      expect(apiBits.markDelivered).toHaveBeenLastCalledWith("delivery-1", {
        platformMessageId: "platform-message-1",
      });
    }
  );

  it("does not report it as failed when the API never comes back, and does not reject", async () => {
    const bits = createBot();
    const apiBits = createApi();
    apiBits.markDelivered.mockRejectedValue(new Error("API down"));

    const delivered = new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(
      createEvent("slack_channel", "C1")
    );
    await vi.runAllTimersAsync();
    await delivered;

    expect(bits.post).toHaveBeenCalledOnce();
    expect(apiBits.markFailed).not.toHaveBeenCalled();
  });

  it("reports a send that failed again, with its own error", async () => {
    const bits = createBot();
    const apiBits = createApi();
    bits.post.mockRejectedValueOnce(new Error("channel_not_found"));
    apiBits.markFailed.mockRejectedValueOnce(new Error("API restarting"));

    const delivered = new AlertDeliveryHandler(bits.bot, apiBits.api).deliver(
      createEvent("slack_channel", "C1")
    );
    await vi.runAllTimersAsync();
    await delivered;

    expect(apiBits.markFailed).toHaveBeenCalledTimes(2);
    expect(apiBits.markFailed).toHaveBeenLastCalledWith(
      "delivery-1",
      expect.objectContaining({ error: "channel_not_found" })
    );
    expect(apiBits.markDelivered).not.toHaveBeenCalled();
  });

  it("hands over the report of either outcome before it makes it", async () => {
    const bits = createBot();
    const apiBits = createApi();
    const outcomes: (() => Promise<void>)[] = [];
    const onOutcome = (report: () => Promise<void>) => void outcomes.push(report);
    apiBits.markDelivered.mockImplementation(async () => expect(outcomes).toHaveLength(1));
    const handler = new AlertDeliveryHandler(bits.bot, apiBits.api);

    await handler.deliver(createEvent("slack_channel", "C1"), onOutcome);
    await outcomes[0]!();
    expect(apiBits.markDelivered).toHaveBeenCalledTimes(2);
    expect(apiBits.markFailed).not.toHaveBeenCalled();

    bits.post.mockRejectedValueOnce(new Error("channel_not_found"));
    await handler.deliver(createEvent("slack_channel", "C1"), onOutcome);
    await outcomes[1]!();
    expect(apiBits.markFailed).toHaveBeenCalledTimes(2);
    expect(apiBits.markFailed).toHaveBeenLastCalledWith(
      "delivery-1",
      expect.objectContaining({ error: "channel_not_found" })
    );
  });
});

describe("AlertDeliveryHandler on WhatsApp", () => {
  const WA_ID = "61400000000";
  const THREAD = `thread-for-${WA_ID}`;
  const HOUR = 60 * 60 * 1000;

  let bits: ReturnType<typeof createBot>;
  let apiBits: ReturnType<typeof createApi>;
  let window: WhatsAppWindow;
  let handler: AlertDeliveryHandler;

  beforeEach(() => {
    bits = createBot();
    apiBits = createApi();
    window = new WhatsAppWindow(state);
    handler = new AlertDeliveryHandler(bits.bot, apiBits.api);
  });

  it("opens the DM through the WhatsApp adapter, on the thread the user's own messages arrive in", async () => {
    const adapter = new NocturneWhatsAppAdapter({
      accessToken: "not-a-token",
      appSecret: "not-a-secret",
      phoneNumberId: "1000",
      verifyToken: "not-a-token",
      userName: "nocturne",
      logger: { info: vi.fn(), warn: vi.fn(), error: vi.fn(), debug: vi.fn(), child: vi.fn() },
    });
    bits.getAdapter.mockReturnValue(adapter as never);

    await handler.deliver(createEvent("whatsapp_dm", `+${WA_ID}`));

    expect(bits.thread).toHaveBeenCalledExactlyOnceWith(`whatsapp:1000:${WA_ID}`);
    expect(bits.post).toHaveBeenCalledOnce();
  });

  it("sends the card while the window is open, and remembers the message for a later failed status", async () => {
    await window.recordInbound(THREAD, Date.now() - HOUR);
    const before = Date.now();

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(bits.post).toHaveBeenCalledOnce();
    expect(apiBits.markDelivered).toHaveBeenCalledOnce();
    const remembered = await window.sentAlert("platform-message-1");
    expect(remembered).toEqual({
      deliveryId: "delivery-1",
      tenantSlug: "acme",
      threadId: THREAD,
      sentAt: expect.any(Number),
    });
    expect(remembered?.sentAt).toBeGreaterThanOrEqual(before);
  });

  it("sends the card to a user it has never heard from, since only Meta knows that window", async () => {
    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(bits.post).toHaveBeenCalledOnce();
    expect(apiBits.markDelivered).toHaveBeenCalledOnce();
  });

  it("does not send into a window known to be closed, and names the window as the reason", async () => {
    await window.recordInbound(THREAD, Date.now() - 25 * HOUR);

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(bits.post).not.toHaveBeenCalled();
    expect(apiBits.markDelivered).not.toHaveBeenCalled();
    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: WINDOW_CLOSED_REASON,
      failure: ChatSendFailure.Refused,
    });
  });

  it("sends up to the last minute of the window, which Meta checks itself", async () => {
    await window.recordInbound(THREAD, Date.now() - 24 * HOUR + 60_000);

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(bits.post).toHaveBeenCalledOnce();
  });

  it("sends the card when the bot's state cannot be read, rather than withhold the alert", async () => {
    await window.recordInbound(THREAD, Date.now() - 25 * HOUR);
    vi.spyOn(state, "get").mockRejectedValueOnce(new Error("connect ECONNREFUSED"));

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(bits.post).toHaveBeenCalledOnce();
    expect(apiBits.markDelivered).toHaveBeenCalledOnce();
  });

  it("names the window when Meta refuses the send outright, and skips the next doomed send", async () => {
    await window.recordInbound(THREAD, Date.now() - 23 * HOUR);
    bits.post.mockRejectedValueOnce(
      new WhatsAppApiError(
        "WhatsApp API error",
        400,
        JSON.stringify({ error: { code: 131047, message: "Re-engagement message" } })
      )
    );

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: WINDOW_CLOSED_REASON,
      failure: ChatSendFailure.Refused,
    });
    await expect(window.isClosed(THREAD, Date.now())).resolves.toBe(true);
  });

  it("leaves a thread it has never heard from unknown when Meta refuses the send, so a later message can open it", async () => {
    bits.post.mockRejectedValueOnce(
      new WhatsAppApiError(
        "WhatsApp API error",
        400,
        JSON.stringify({ error: { code: 131047, message: "Re-engagement message" } })
      )
    );

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));
    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(apiBits.markFailed).toHaveBeenCalledWith("delivery-1", {
      error: WINDOW_CLOSED_REASON,
      failure: ChatSendFailure.Refused,
    });
    expect(bits.post).toHaveBeenCalledTimes(2);
  });

  it("reports a failure Meta sent before the alert was remembered, in place of the delivery", async () => {
    await window.recordInbound(THREAD, Date.now() - 23 * HOUR);
    await window.rememberEarlyFailure("platform-message-1", {
      reason: WINDOW_CLOSED_REASON,
      windowClosed: true,
    });

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(apiBits.markDelivered).not.toHaveBeenCalled();
    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: WINDOW_CLOSED_REASON,
      failure: ChatSendFailure.Refused,
      platformMessageId: "platform-message-1",
    });
    await expect(window.isClosed(THREAD, Date.now())).resolves.toBe(true);
  });

  it("reports an early failure for another reason as Meta gave it, on the message it sent", async () => {
    await window.recordInbound(THREAD, Date.now() - 23 * HOUR);
    await window.rememberEarlyFailure("platform-message-1", {
      reason: "Message undeliverable",
      windowClosed: false,
    });

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(apiBits.markDelivered).not.toHaveBeenCalled();
    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: "Message undeliverable",
      platformMessageId: "platform-message-1",
    });
    await expect(window.isClosed(THREAD, Date.now())).resolves.toBe(false);
  });

  it("reports a card that went out as delivered when the bot's state cannot remember it", async () => {
    vi.spyOn(state, "set").mockRejectedValue(new Error("connect ECONNREFUSED"));

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(bits.post).toHaveBeenCalledOnce();
    expect(apiBits.markDelivered).toHaveBeenCalledOnce();
    expect(apiBits.markFailed).not.toHaveBeenCalled();
  });

  it("reports any other refusal as Meta gave it", async () => {
    bits.post.mockRejectedValueOnce(
      new WhatsAppApiError(
        "WhatsApp API error",
        400,
        JSON.stringify({ error: { code: 131026, message: "Message undeliverable" } })
      )
    );

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: expect.stringContaining("Message undeliverable"),
      failure: ChatSendFailure.Refused,
    });
    await expect(window.isClosed(THREAD, Date.now())).resolves.toBe(false);
  });

  it("leaves the other platforms' delivery alone", async () => {
    await handler.deliver(createEvent("telegram_dm", "123456789"));

    expect(apiBits.markDelivered).toHaveBeenCalledOnce();
    await expect(window.sentAlert("platform-message-1")).resolves.toBeNull();
  });
});

describe("AlertDeliveryHandler on WhatsApp with an alert template", () => {
  const WA_ID = "61400000000";
  const THREAD = `whatsapp:1000:${WA_ID}`;
  const HOUR = 60 * 60 * 1000;
  const WINDOW_REFUSAL = () =>
    new WhatsAppApiError(
      "WhatsApp API error",
      400,
      JSON.stringify({ error: { code: 131047, message: "Re-engagement message" } })
    );

  let bits: ReturnType<typeof createBot>;
  let apiBits: ReturnType<typeof createApi>;
  let window: WhatsAppWindow;
  let handler: AlertDeliveryHandler;
  let sendTemplate: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    bits = createBot();
    apiBits = createApi();
    window = new WhatsAppWindow(state);
    handler = new AlertDeliveryHandler(bits.bot, apiBits.api);
    const adapter = new NocturneWhatsAppAdapter({
      accessToken: "not-a-token",
      appSecret: "not-a-secret",
      phoneNumberId: "1000",
      verifyToken: "not-a-token",
      userName: "nocturne",
      logger: { info: vi.fn(), warn: vi.fn(), error: vi.fn(), debug: vi.fn(), child: vi.fn() },
      alertTemplate: { name: "nocturne_alert", language: "en" },
    });
    sendTemplate = vi.fn().mockResolvedValue({ id: "wamid.template", threadId: THREAD, raw: {} });
    adapter.sendTemplate = sendTemplate as never;
    bits.getAdapter.mockReturnValue(adapter as never);
  });

  it("sends the template, not the card, into a window known to be closed", async () => {
    await window.recordInbound(THREAD, Date.now() - 25 * HOUR);

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(bits.post).not.toHaveBeenCalled();
    expect(sendTemplate).toHaveBeenCalledExactlyOnceWith(
      THREAD,
      expect.objectContaining({ name: "nocturne_alert", language: "en" })
    );
    expect(apiBits.markDelivered).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      platformMessageId: "wamid.template",
    });
    expect(apiBits.markFailed).not.toHaveBeenCalled();
    await expect(window.sentAlert("wamid.template")).resolves.toMatchObject({
      deliveryId: "delivery-1",
      threadId: THREAD,
    });
  });

  it("sends the card while the window is open, keeping the template to send if Meta fails it for the window", async () => {
    await window.recordInbound(THREAD, Date.now() - HOUR);

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(bits.post).toHaveBeenCalledOnce();
    expect(sendTemplate).not.toHaveBeenCalled();
    await expect(window.sentAlert("platform-message-1")).resolves.toMatchObject({
      fallback: true,
    });
  });

  describe("to a recipient who reads mmol/L", () => {
    const event = () => {
      const sent = createEvent("whatsapp_dm", WA_ID);
      return {
        ...sent,
        recipient: { ...sent.recipient, display: { unit: "mmol/L" as const } },
      };
    };
    const body = expect.objectContaining({
      components: expect.arrayContaining([
        expect.objectContaining({
          parameters: expect.arrayContaining([{ type: "text", text: "3.0 mmol/L v" }]),
        }),
      ]),
    });

    it("writes the template in it", async () => {
      await window.recordInbound(THREAD, Date.now() - 25 * HOUR);

      await handler.deliver(event());

      expect(sendTemplate).toHaveBeenCalledExactlyOnceWith(THREAD, body);
    });

    it("writes the card in it, and keeps it for the template Meta may need later", async () => {
      await handler.deliver(event());

      expect(cardTexts(bits.post.mock.calls[0]?.[0])).toContain("Alex is 3.0 mmol/L v");
      await expect(window.sentAlert("platform-message-1")).resolves.toMatchObject({
        fallback: true,
        unit: "mmol/L",
      });
    });
  });

  it("sends the template when Meta refuses the card for the window at once", async () => {
    bits.post.mockRejectedValueOnce(WINDOW_REFUSAL());

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(sendTemplate).toHaveBeenCalledOnce();
    expect(apiBits.markDelivered).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      platformMessageId: "wamid.template",
    });
    expect(apiBits.markFailed).not.toHaveBeenCalled();
  });

  it("sends the template when Meta failed the card for the window before it was remembered", async () => {
    await window.rememberEarlyFailure("platform-message-1", {
      reason: WINDOW_CLOSED_REASON,
      windowClosed: true,
    });

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(sendTemplate).toHaveBeenCalledOnce();
    expect(apiBits.markDelivered).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      platformMessageId: "wamid.template",
    });
    expect(apiBits.markFailed).not.toHaveBeenCalled();
  });

  it("records Meta's reason when the template is refused into a window known to be closed, sending it once", async () => {
    await window.recordInbound(THREAD, Date.now() - 25 * HOUR);
    sendTemplate.mockRejectedValueOnce(WINDOW_REFUSAL());

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(sendTemplate).toHaveBeenCalledOnce();
    expect(apiBits.markDelivered).not.toHaveBeenCalled();
    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: expect.stringContaining("Re-engagement message"),
      failure: ChatSendFailure.Refused,
      platformMessageId: undefined,
    });
  });

  it("does not fail a template that went out when recording it as sent fails", async () => {
    await window.recordInbound(THREAD, Date.now() - 25 * HOUR);
    apiBits.markDelivered.mockRejectedValueOnce(new Error("API restarting"));

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(sendTemplate).toHaveBeenCalledOnce();
    expect(apiBits.markFailed).not.toHaveBeenCalled();
    expect(apiBits.markDelivered).toHaveBeenCalledTimes(2);
  });

  it("stops reporting a card once the status webhook sends the template in its place", async () => {
    apiBits.markDelivered.mockImplementationOnce(async () => {
      await window.claimFallback("platform-message-1");
      throw new Error("API restarting");
    });

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(bits.post).toHaveBeenCalledOnce();
    expect(apiBits.markDelivered).toHaveBeenCalledOnce();
  });

  it("sends nothing when the status webhook claimed the template first, and forgets the card", async () => {
    await window.rememberEarlyFailure("platform-message-1", {
      reason: WINDOW_CLOSED_REASON,
      windowClosed: true,
    });
    await window.claimFallback("platform-message-1");

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(sendTemplate).not.toHaveBeenCalled();
    expect(apiBits.markDelivered).not.toHaveBeenCalled();
    expect(apiBits.markFailed).not.toHaveBeenCalled();
    await expect(window.sentAlert("platform-message-1")).resolves.toBeNull();
  });

  it("fails the alert for the window, sending no template, when it cannot tell whether the template was claimed", async () => {
    await window.rememberEarlyFailure("platform-message-1", {
      reason: WINDOW_CLOSED_REASON,
      windowClosed: true,
    });
    vi.spyOn(state, "setIfNotExists").mockRejectedValue(new Error("connect ECONNREFUSED"));

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(sendTemplate).not.toHaveBeenCalled();
    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: WINDOW_CLOSED_REASON,
      failure: ChatSendFailure.Refused,
      platformMessageId: "platform-message-1",
    });
  });

  it("reports a template that went out as delivered when the bot's state cannot remember it", async () => {
    await window.recordInbound(THREAD, Date.now() - 25 * HOUR);
    vi.spyOn(state, "set").mockRejectedValue(new Error("connect ECONNREFUSED"));

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(sendTemplate).toHaveBeenCalledOnce();
    expect(apiBits.markDelivered).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      platformMessageId: "wamid.template",
    });
    expect(apiBits.markFailed).not.toHaveBeenCalled();
  });

  it("records the template failed when Meta failed it before it was remembered", async () => {
    await window.recordInbound(THREAD, Date.now() - 25 * HOUR);
    sendTemplate.mockImplementationOnce(async () => {
      await window.rememberEarlyFailure("wamid.template", {
        reason: "Message undeliverable",
        failure: ChatSendFailure.NotSent,
        windowClosed: false,
      });
      return { id: "wamid.template", threadId: THREAD, raw: {} };
    });

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(apiBits.markDelivered).not.toHaveBeenCalled();
    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: "Message undeliverable",
      failure: ChatSendFailure.NotSent,
      platformMessageId: "wamid.template",
    });
  });

  it("sends no template for a notice that a rule is on hold, and fails it for the window", async () => {
    await window.recordInbound(THREAD, Date.now() - 25 * HOUR);
    const event = createEvent("whatsapp_dm", WA_ID);

    await handler.deliver({ ...event, payload: { ...event.payload, kind: "held" } });

    expect(sendTemplate).not.toHaveBeenCalled();
    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: WINDOW_CLOSED_REASON,
      failure: ChatSendFailure.Refused,
      platformMessageId: undefined,
    });
  });

  it("logs and reports a refused template without where it went", async () => {
    bits.post.mockRejectedValueOnce(WINDOW_REFUSAL());
    sendTemplate.mockRejectedValueOnce(new Error(`No WhatsApp user ${WA_ID}`));

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    const written = [...loggedText(), JSON.stringify(apiBits.markFailed.mock.calls)].join("\n");
    expect(written).toContain("The alert template failed for delivery-1: Error: No WhatsApp user");
    expect(written).not.toContain(WA_ID);
  });

  it("records Meta's reason when the template is refused as well", async () => {
    bits.post.mockRejectedValueOnce(WINDOW_REFUSAL());
    sendTemplate.mockRejectedValueOnce(
      new Error("Template name does not exist in the translation")
    );

    await handler.deliver(createEvent("whatsapp_dm", WA_ID));

    expect(apiBits.markDelivered).not.toHaveBeenCalled();
    expect(apiBits.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: "Template name does not exist in the translation",
      failure: ChatSendFailure.Unknown,
    });
  });
});

describe("AlertDeliveryHandler.deliverNotice", () => {
  const notice = {
    deliveryId: "notice-1",
    channelType: "resend_email",
    destination: "alerts@example.org",
    tenantSlug: "acme",
    kind: RelayNoticeKind.RelayStopped,
    site: "Alex at home",
    since: "2026-12-25T08:01:00Z",
    clock: {},
  };

  it("posts plain text to the destination and records it", async () => {
    const { bot, post, openDM } = createBot();
    const { api, markDelivered, markFailed } = createApi();

    await new AlertDeliveryHandler(bot, api).deliverNotice(notice);

    expect(openDM).toHaveBeenCalledExactlyOnceWith("alerts@example.org");
    expect(post).toHaveBeenCalledExactlyOnceWith(expect.stringMatching(/^Alex at home: /));
    expect(markDelivered).toHaveBeenCalledExactlyOnceWith("notice-1", {
      platformMessageId: "platform-message-1",
    });
    expect(markFailed).not.toHaveBeenCalled();
  });

  it("reports a failure before the post as not sent and one of the post as unknown", async () => {
    const { bot, post, openDM } = createBot();
    const { api, markDelivered, markFailed } = createApi();
    const handler = new AlertDeliveryHandler(bot, api);

    openDM.mockRejectedValueOnce(new Error("no thread"));
    await handler.deliverNotice(notice);
    post.mockRejectedValueOnce(new Error("socket closed"));
    await handler.deliverNotice(notice);

    expect(markFailed.mock.calls.map((call) => call[1].failure)).toEqual([
      ChatSendFailure.NotSent,
      ChatSendFailure.Unknown,
    ]);
    expect(markDelivered).not.toHaveBeenCalled();
  });

  it("does not report a sent notice as failed when its record fails", async () => {
    const { bot } = createBot();
    const { api, markDelivered, markFailed } = createApi();
    markDelivered.mockRejectedValue(Object.assign(new Error("gone"), { status: 404 }));

    await new AlertDeliveryHandler(bot, api).deliverNotice(notice);

    expect(markFailed).not.toHaveBeenCalled();
  });
});
