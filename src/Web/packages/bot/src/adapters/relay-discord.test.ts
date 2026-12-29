import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { Chat, toCardElement, type CardElement } from "chat";
import { createMemoryState } from "@chat-adapter/state-memory";
import { encodeDiscordCustomId } from "@chat-adapter/discord";
import type { RelayDiscordSendRequest, RelayDiscordSendResult } from "@nocturne/api-client";
import {
  RelayDiscordAdapter,
  RelayDiscordError,
  parseRelayInbound,
  type RelayInbound,
} from "./relay-discord.js";
import { AlertCard } from "../cards/alert.js";
import { withAlertAccent } from "../lib/severity.js";
import { withAlertSend } from "../lib/alert-send.js";
import { registerAlertCommands } from "../commands/alerts.js";
import { runWithContext, type BotRequestContext } from "../lib/request-context.js";
import type { AlertPayload, BotApiClient } from "../types.js";

const logger = {
  info: vi.fn(),
  warn: vi.fn(),
  error: vi.fn(),
  debug: vi.fn(),
  child: () => logger,
};

const CRITICAL_RGB = 0xe7000b;

const card = (): CardElement =>
  toCardElement(
    AlertCard({
      payload: {
        tenantId: "018f2a1b-3c4d-7000-8000-a1b2c3d4e5f6",
        excursionId: "33333333-3333-3333-3333-333333333333",
        ruleName: "Urgent low",
        subjectName: "Alex",
        glucoseValue: 54,
        trend: "SingleDown",
        readingTimestamp: "2026-01-01T00:00:00.000Z",
        severity: "critical",
      } as unknown as AlertPayload,
    })
  )!;

describe("RelayDiscordAdapter", () => {
  let sent: RelayDiscordSendRequest[];
  let answer: (request: RelayDiscordSendRequest) => RelayDiscordSendResult;
  let fetchMock: ReturnType<typeof vi.fn>;

  const adapter = () =>
    new RelayDiscordAdapter({
      applicationId: "1100000000000000001",
      send: async (request) => {
        sent.push(request);
        return answer(request);
      },
    });

  beforeEach(() => {
    sent = [];
    answer = () => ({ ok: true, messageId: "900", channelId: "800" });
    fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);
  });

  afterEach(() => vi.unstubAllGlobals());

  it("sends an alert to a person's direct messages as an alert, coloured, through the relay alone", async () => {
    const relay = adapter();
    const thread = await relay.openDM("123456789012345678");

    const message = await withAlertSend(() =>
      withAlertAccent("critical", () => relay.postMessage(thread, card()))
    );

    expect(thread).toBe("discord:@me:relay-user-123456789012345678");
    expect(message.id).toBe("900");
    expect(sent).toHaveLength(1);
    expect(sent[0]).toMatchObject({
      op: "message.create",
      to: { user: "123456789012345678" },
      priority: "alert",
    });
    expect(Object.keys(sent[0]!.message)).toEqual(expect.arrayContaining(["embeds"]));
    expect(
      Object.keys(sent[0]!.message).every((k) =>
        ["content", "embeds", "components", "allowed_mentions"].includes(k)
      )
    ).toBe(true);
    expect(sent[0]!.message.embeds[0].color).toBe(CRITICAL_RGB);
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it("sends every other message to a channel as a command", async () => {
    await adapter().postMessage("discord:42:555", "5.4 mmol/L");

    expect(sent[0]).toMatchObject({
      op: "message.create",
      to: { channel: "555" },
      priority: "command",
      message: { content: "5.4 mmol/L" },
    });
  });

  it("edits and deletes a message by its id", async () => {
    const relay = adapter();
    await relay.editMessage("discord:42:555", "901", "edited");
    await relay.deleteMessage("discord:42:555", "901");

    expect(sent.map((s) => [s.op, s.messageId])).toEqual([
      ["message.edit", "901"],
      ["message.delete", "901"],
    ]);
    expect(sent[1]!.message).toBeUndefined();
  });

  it("reports what the relay refused, and whether the relay is at fault", async () => {
    answer = () => ({ ok: false, error: "discord_unavailable", relayFault: true });

    const error = await adapter()
      .postMessage("discord:42:555", "hi")
      .catch((e: unknown) => e);

    expect(error).toBeInstanceOf(RelayDiscordError);
    expect(error).toMatchObject({ code: "discord_unavailable", relayFault: true });
  });

  it("names Discord's own refusal without calling it the relay's fault", async () => {
    answer = () => ({
      ok: false,
      error: "discord_refused",
      status: 403,
      code: 50007,
      relayFault: false,
    });

    const error = await adapter()
      .postMessage("discord:@me:relay-user-1", "hi")
      .catch((e: unknown) => e);

    expect(error).toMatchObject({ code: "discord_refused", relayFault: false });
    expect(String(error)).toContain("50007");
  });

  it("does not count a refusal against the relay when the answer does not say whose fault it is", () => {
    expect(new RelayDiscordError({ ok: false, error: "discord_refused" }).relayFault).toBe(false);
  });

  it("refuses the Discord webhook, which only the relay hears", async () => {
    const response = await adapter().handleWebhook(
      new Request("https://nocturne.test/api/v4/bot/webhook/discord", {
        method: "POST",
        body: "{}",
      })
    );

    expect(response.status).toBe(401);
  });

  it("refuses a forwarded gateway event", async () => {
    const event = { type: "GATEWAY_MESSAGE_CREATE", timestamp: 1, data: {} };
    const response = await adapter().handleWebhook(
      new Request("https://nocturne.test/api/v4/bot/webhook/discord", {
        method: "POST",
        headers: { "x-discord-gateway-token": "relay" },
        body: JSON.stringify(event),
      })
    );

    expect(response.status).toBe(401);
  });

  describe("an interaction the relay routed here", () => {
    const inbound = (overrides: Partial<RelayInbound>): RelayInbound => ({
      id: "in-1",
      interaction: "ref-1",
      kind: "command",
      user: { id: "123456789012345678", username: "dana", globalName: "Dana" },
      channel: { id: "555", guildId: null, dm: true },
      command: { name: "bg", options: {} },
      ...overrides,
    });

    async function botWith(register: (bot: Chat) => void) {
      const relay = adapter();
      const bot = new Chat({
        userName: "nocturne",
        adapters: { discord: relay },
        state: createMemoryState(),
        logger,
      });
      register(bot);
      await bot.initialize();
      return relay;
    }

    const until = async (condition: () => boolean) => {
      for (let i = 0; i < 100 && !condition(); i++) await new Promise((r) => setTimeout(r, 10));
      expect(condition()).toBe(true);
    };

    it("answers a command with a reply to the relay's interaction", async () => {
      const seen: { text: string; channel: string; user: string }[] = [];
      const relay = await botWith((bot) =>
        bot.onSlashCommand("/bg", async (event) => {
          seen.push({ text: event.text, channel: event.channel.id, user: event.user.userId });
          await event.channel.post("5.4 mmol/L");
        })
      );

      relay.handleInbound(inbound({ command: { name: "bg", options: { label: "lily" } } }));
      await until(() => sent.length === 1);

      expect(seen).toEqual([
        {
          text: "lily",
          channel: "discord:@me:relay-user-123456789012345678",
          user: "123456789012345678",
        },
      ]);
      expect(sent[0]).toMatchObject({
        op: "interaction.reply",
        interaction: "ref-1",
        ephemeral: false,
        message: { content: "5.4 mmol/L" },
      });
    });

    it("answers privately with an ephemeral reply", async () => {
      const relay = await botWith((bot) =>
        bot.onSlashCommand("/status", async (event) => {
          await event.channel.postEphemeral(event.user, "Linked to Lily.", { fallbackToDM: true });
        })
      );

      relay.handleInbound(
        inbound({
          channel: { id: "555", guildId: "42", dm: false },
          command: { name: "status", options: {} },
        })
      );
      await until(() => sent.length === 1);

      expect(sent[0]).toMatchObject({
        op: "interaction.reply",
        interaction: "ref-1",
        ephemeral: true,
        message: { content: "Linked to Lily." },
      });
    });

    const press = () =>
      inbound({
        kind: "component",
        command: undefined,
        component: {
          customId: encodeDiscordCustomId("ack_alert", "excursion-1"),
          messageId: "900",
        },
      });

    it("answers a button press with a public follow-up to its interaction, never an edit of the card", async () => {
      const actions: { value?: string; messageId: string }[] = [];
      const relay = await botWith((bot) =>
        bot.onAction("ack_alert", async (event) => {
          actions.push({ value: event.value, messageId: event.messageId });
          await event.thread?.post("Acknowledged.");
        })
      );

      relay.handleInbound(press());
      await until(() => sent.length === 1);

      expect(actions).toEqual([{ value: "excursion-1", messageId: "900" }]);
      expect(sent[0]).toMatchObject({
        op: "interaction.reply",
        interaction: "ref-1",
        ephemeral: false,
        message: { content: "Acknowledged." },
      });
      expect(sent.some((s) => s.op === "message.edit")).toBe(false);
    });

    it("answers a press from a person with no link privately, never with a public reply", async () => {
      const relay = await botWith(registerAlertCommands);
      const context: BotRequestContext = {
        unscopedApi: {
          directory: { resolve: vi.fn().mockResolvedValue([]) },
        } as unknown as BotApiClient,
        scopedApiFactory: vi.fn(),
        resolvedTenantSlug: null,
        resolvedLink: null,
      };

      runWithContext(context, () => relay.handleInbound(press()));
      await until(() => sent.length === 1);
      await new Promise((r) => setTimeout(r, 50));

      expect(sent).toHaveLength(1);
      expect(sent[0]).toMatchObject({
        op: "interaction.reply",
        interaction: "ref-1",
        ephemeral: true,
      });
      expect(sent[0]!.message.content).toContain("/connect");
      expect(context.scopedApiFactory).not.toHaveBeenCalled();
    });
  });
});

describe("parseRelayInbound", () => {
  const frame = {
    id: "in-1",
    platform: "discord",
    interaction: "ref-1",
    kind: "command",
    user: { id: "123456789012345678", username: "dana", global_name: null },
    channel: { id: "555", guild_id: "42", dm: false },
    command: { name: "bg", options: { label: "lily", hours: 3, nested: { no: 1 } } },
  };

  it("reads a command, keeping only plain option values", () => {
    expect(parseRelayInbound(frame)).toEqual({
      id: "in-1",
      interaction: "ref-1",
      kind: "command",
      user: { id: "123456789012345678", username: "dana", globalName: null },
      channel: { id: "555", guildId: "42", dm: false },
      command: { name: "bg", options: { label: "lily", hours: 3 } },
    });
  });

  it("reads a button press", () => {
    const { command: _command, ...rest } = frame;
    expect(
      parseRelayInbound({
        ...rest,
        kind: "component",
        component: { custom_id: "ack_alert:1", message_id: "900" },
      })?.component
    ).toEqual({ customId: "ack_alert:1", messageId: "900" });
  });

  it.each([
    ["another platform", { ...frame, platform: "telegram" }],
    ["another kind", { ...frame, kind: "modal" }],
    ["a user id that is not Discord's", { ...frame, user: { id: "dana" } }],
    ["no interaction", { ...frame, interaction: undefined }],
    ["an interaction reference too long", { ...frame, interaction: "x".repeat(65) }],
    ["a command with no name", { ...frame, command: { options: {} } }],
    ["a button with no message", { ...frame, kind: "component", component: { custom_id: "a" } }],
    ["no object at all", "inbound"],
  ])("refuses %s", (_why, body) => {
    expect(parseRelayInbound(body)).toBeNull();
  });
});
