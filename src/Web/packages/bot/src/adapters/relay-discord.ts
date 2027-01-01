import { DiscordAdapter, decodeDiscordCustomId } from "@chat-adapter/discord";
import type { RelayDiscordSendRequest, RelayDiscordSendResult } from "@nocturne/api-client";
import type {
  AdapterPostableMessage,
  EphemeralMessage,
  Logger,
  PostEphemeralOptions,
  UserInfo,
  WebhookOptions,
} from "chat";
import { isAlertSend } from "../lib/alert-send.js";
import { withAccent } from "./accented-discord.js";

/** Sends one frame's worth of Discord work through Nocturne Relay and returns the relay's answer. */
export type RelayDiscordTransport = (
  request: RelayDiscordSendRequest
) => Promise<RelayDiscordSendResult>;

/** Discord through Nocturne Relay: the relay's shared application, and the way to it. */
export interface RelayChatConnection {
  applicationId: string;
  send: RelayDiscordTransport;
}

/**
 * A Discord command or button press the relay routed to this instance (wire protocol v1.4 section
 * 2).
 */
export interface RelayInbound {
  id: string;
  interaction: string;
  kind: "command" | "component";
  user: { id: string; username: string; globalName: string | null };
  channel: { id: string; guildId: string | null; dm: boolean };
  command?: { name: string; options: Record<string, string | number | boolean> };
  component?: { customId: string; messageId: string };
}

/**
 * A send the relay refused, or that never reached it. `relayFault` says the relay failed it, not
 * its destination, so an alert falls back (wire protocol v1.4 section 4).
 */
export class RelayDiscordError extends Error {
  readonly code: string;
  readonly relayFault: boolean;

  constructor(result: RelayDiscordSendResult) {
    const code = result.error ?? "unknown";
    const detail = [
      result.field && `field ${result.field}`,
      result.scope && `scope ${result.scope}`,
      result.status !== undefined && `Discord status ${result.status}`,
      result.code !== undefined && `Discord code ${result.code}`,
    ].filter(Boolean);
    super(
      code === "not_linked"
        ? "Nocturne Relay did not send the Discord message: not_linked (the relay holds no link for this Discord account; the person must run /connect in Discord)"
        : `Nocturne Relay did not send the Discord message: ${code}${detail.length ? ` (${detail.join(", ")})` : ""}`
    );
    this.name = "RelayDiscordError";
    this.code = code;
    this.relayFault = result.relayFault ?? false;
  }
}

/**
 * The prefix of the channel id this adapter gives a person's direct messages. The relay keeps the
 * real direct-message channel to itself and is addressed by the user, so the user travels in its
 * place.
 */
const RELAY_DM_PREFIX = "relay-user-";

/** The fields of a message the relay takes; it refuses a message with any other. */
const MESSAGE_FIELDS = ["content", "embeds", "components"] as const;

const MESSAGES_PATH = /^\/channels\/([^/]+)\/messages$/;
const MESSAGE_PATH = /^\/channels\/([^/]+)\/messages\/([^/]+)$/;
const TYPING_PATH = /^\/channels\/[^/]+\/typing$/;
const INTERACTION_PATH = /^\/webhooks\/[^/]+\/([^/?]+)(?:\/messages\/@original|\?wait=true)$/;

/** Discord's flag for a message only its recipient sees. */
const EPHEMERAL_FLAG = 64;

const isObject = (value: unknown): value is Record<string, unknown> =>
  typeof value === "object" && value !== null;

const unsupported = () =>
  new RelayDiscordError({ ok: false, error: "unsupported", relayFault: false });

/** The message as the relay takes it: its own fields only, mentions limited to named users. */
function relayMessage(body: unknown): Record<string, unknown> {
  const accented = withAccent(body);
  const message: Record<string, unknown> = {};
  if (!isObject(accented)) return message;
  for (const field of MESSAGE_FIELDS) {
    if (accented[field] !== undefined) message[field] = accented[field];
  }
  const mentions = accented["allowed_mentions"];
  if (isObject(mentions)) {
    message["allowed_mentions"] = {
      users: Array.isArray(mentions["users"]) ? mentions["users"] : [],
    };
  }
  return message;
}

function isEphemeral(body: unknown): boolean {
  const flags = isObject(body) && typeof body["flags"] === "number" ? body["flags"] : 0;
  return Math.floor(flags / EPHEMERAL_FLAG) % 2 === 1;
}

/** A Discord answer the base adapter reads `id` and `channel_id` from. */
function sentResponse(result: RelayDiscordSendResult): Response {
  return Response.json({ id: result.messageId ?? "", channel_id: result.channelId ?? "" });
}

/**
 * The Discord adapter when Discord goes through Nocturne Relay (wire protocol v1.4): the relay's
 * shared application, no bot token here, and every Discord call the bot makes sent to the relay as
 * a `send` frame by way of the API. Commands and button presses arrive from the relay through
 * {@link handleInbound}; the Discord webhook is refused, since the relay alone hears Discord.
 *
 * The relay answers Discord itself and defers each interaction privately, so a reply to one is an
 * `interaction.reply`, and every reply is a follow-up that honours its ephemeral flag (protocol
 * v1.4.1): a public answer to a slash command comes as a public follow-up, and the relay never
 * edits the message a pressed button was on.
 */
export class RelayDiscordAdapter extends DiscordAdapter {
  private readonly send: RelayDiscordTransport;

  constructor(connection: RelayChatConnection & { logger?: Logger }) {
    super({
      logger: connection.logger,
      // Never sent anywhere: discordFetch below goes to the relay. The base adapter requires one.
      botToken: "relay",
      applicationId: connection.applicationId,
      webhookVerifier: () => false,
    });
    this.send = connection.send;
  }

  /** The relay alone hears Discord, so no request here is Discord's. */
  override async handleWebhook(_request: Request, _options?: WebhookOptions): Promise<Response> {
    return new Response("Discord is received through Nocturne Relay", { status: 401 });
  }

  /** Whether `channelId` is a person's direct messages as this adapter names them. */
  static isDirectMessage(channelId: string): boolean {
    return channelId.startsWith(RELAY_DM_PREFIX);
  }

  private async sendThroughRelay(
    request: RelayDiscordSendRequest
  ): Promise<RelayDiscordSendResult> {
    const result = await this.send(request);
    if (!result.ok) throw new RelayDiscordError(result);
    return result;
  }

  protected override async discordFetch(
    path: string,
    method: string,
    body?: unknown
  ): Promise<Response> {
    if (method === "POST" && path === "/users/@me/channels") {
      const recipient = isObject(body) ? body["recipient_id"] : undefined;
      if (typeof recipient !== "string")
        throw new RelayDiscordError({ ok: false, error: "invalid_message", field: "to" });
      return Response.json({ id: `${RELAY_DM_PREFIX}${recipient}` });
    }

    if (method === "POST" && TYPING_PATH.test(path)) {
      return new Response(null, { status: 204 });
    }

    const channel = method === "POST" ? path.match(MESSAGES_PATH)?.[1] : undefined;
    if (channel) {
      return sentResponse(
        await this.sendThroughRelay({
          op: "message.create",
          to: RelayDiscordAdapter.isDirectMessage(channel)
            ? { user: channel.slice(RELAY_DM_PREFIX.length) }
            : { channel },
          priority: isAlertSend() ? "alert" : "command",
          message: relayMessage(body),
        })
      );
    }

    const messageId = path.match(MESSAGE_PATH)?.[2];
    if (messageId && method === "PATCH") {
      return sentResponse(
        await this.sendThroughRelay({ op: "message.edit", messageId, message: relayMessage(body) })
      );
    }
    if (messageId && method === "DELETE") {
      return sentResponse(await this.sendThroughRelay({ op: "message.delete", messageId }));
    }

    throw unsupported();
  }

  protected override async discordInteractionFetch(
    path: string,
    _method: string,
    body?: unknown
  ): Promise<Response> {
    const interaction = path.match(INTERACTION_PATH)?.[1];
    if (!interaction) throw unsupported();
    return sentResponse(
      await this.sendThroughRelay({
        op: "interaction.reply",
        interaction,
        ephemeral: isEphemeral(body),
        message: relayMessage(body),
      })
    );
  }

  protected override async discordInteractionFetchWithFiles(): Promise<Response> {
    throw unsupported();
  }

  protected override async postMessageWithFiles(): Promise<never> {
    throw unsupported();
  }

  /** The relay looks up no Discord user for an instance. */
  override async getUser(): Promise<UserInfo | null> {
    return null;
  }

  /**
   * Inside an interaction, a reply only the person sees; elsewhere, with `fallbackToDM`, a direct
   * message. The relay has no ephemeral message outside an interaction.
   */
  async postEphemeral(
    threadId: string,
    userId: string,
    message: AdapterPostableMessage,
    options?: PostEphemeralOptions
  ): Promise<EphemeralMessage | null> {
    const context = this.requestContext.getStore()?.slashCommand;
    if (context?.channelId === threadId) {
      context.initialResponseSent = true;
      const result = await this.sendThroughRelay({
        op: "interaction.reply",
        interaction: context.interactionToken,
        ephemeral: true,
        message: relayMessage(this.buildMessagePayload(message).payload),
      });
      return { id: result.messageId ?? "", threadId, usedFallback: false, raw: result };
    }

    if (!options?.fallbackToDM) return null;
    const directMessages = await this.openDM(userId);
    const sent = await this.postMessage(directMessages, message);
    return { id: sent.id, threadId: directMessages, usedFallback: true, raw: sent.raw };
  }

  /**
   * Runs a command or button press the relay routed here, as the Discord webhook would, with its
   * replies going back to the relay's interaction.
   */
  handleInbound(inbound: RelayInbound, options?: WebhookOptions): void {
    const chat = this.chat;
    if (!chat) {
      this.logger.warn("Chat instance not initialized, ignoring a relayed interaction");
      return;
    }

    const channelId = this.encodeThreadId(
      inbound.channel.dm
        ? { guildId: "@me", channelId: `${RELAY_DM_PREFIX}${inbound.user.id}` }
        : { guildId: inbound.channel.guildId ?? "@me", channelId: inbound.channel.id }
    );
    const user = {
      userId: inbound.user.id,
      userName: inbound.user.username,
      fullName: inbound.user.globalName || inbound.user.username,
      isBot: false,
      isMe: false,
    };
    const context = {
      slashCommand: {
        channelId,
        interactionToken: inbound.interaction,
        initialResponseSent: false,
      },
    };

    if (inbound.kind === "command" && inbound.command) {
      const { command, text } = this.parseSlashCommand(
        inbound.command.name,
        Object.entries(inbound.command.options).map(([name, value]) =>
          typeof value === "string"
            ? { name, type: 3, value }
            : typeof value === "number"
              ? { name, type: 10, value }
              : { name, type: 5, value }
        )
      );
      this.requestContext.run(context, () =>
        chat.processSlashCommand(
          { command, text, user, adapter: this, raw: inbound, channelId },
          options
        )
      );
      return;
    }

    if (inbound.kind === "component" && inbound.component) {
      const decoded = decodeDiscordCustomId(inbound.component.customId);
      const messageId = inbound.component.messageId;
      this.requestContext.run(context, () =>
        chat.processAction(
          {
            actionId: decoded.actionId,
            value: decoded.value ?? decoded.actionId,
            user,
            messageId,
            threadId: channelId,
            adapter: this,
            raw: inbound,
          },
          options
        )
      );
    }
  }
}

const text = (value: unknown): string | undefined =>
  typeof value === "string" ? value : undefined;
const SNOWFLAKE = /^\d{1,20}$/;
const isOptionValue = (entry: [string, unknown]): entry is [string, string | number | boolean] =>
  typeof entry[1] === "string" || typeof entry[1] === "number" || typeof entry[1] === "boolean";

/** The inbound frame the API handed on, or null when it is not one this adapter runs. */
export function parseRelayInbound(body: unknown): RelayInbound | null {
  if (!isObject(body)) return null;
  const id = text(body["id"]);
  const interaction = text(body["interaction"]);
  const kind = body["kind"];
  const user = body["user"];
  const channel = body["channel"];
  if (
    body["platform"] !== "discord" ||
    !id ||
    !interaction ||
    interaction.length > 64 ||
    (kind !== "command" && kind !== "component") ||
    !isObject(user) ||
    !isObject(channel)
  ) {
    return null;
  }

  const userId = text(user["id"]);
  const channelId = text(channel["id"]);
  if (!userId || !SNOWFLAKE.test(userId) || !channelId) return null;

  const inbound: RelayInbound = {
    id,
    interaction,
    kind,
    user: {
      id: userId,
      username: text(user["username"]) ?? userId,
      globalName: text(user["global_name"]) ?? null,
    },
    channel: {
      id: channelId,
      guildId: text(channel["guild_id"]) ?? null,
      dm: channel["dm"] === true,
    },
  };

  const command = body["command"];
  if (kind === "command") {
    const name = isObject(command) ? text(command["name"]) : undefined;
    if (!name || !isObject(command)) return null;
    const options = command["options"];
    inbound.command = {
      name,
      options: Object.fromEntries(
        Object.entries(isObject(options) ? options : {}).filter(isOptionValue)
      ),
    };
  }

  const component = body["component"];
  if (kind === "component") {
    const customId = isObject(component) ? text(component["custom_id"]) : undefined;
    const messageId = isObject(component) ? text(component["message_id"]) : undefined;
    if (!customId || !messageId) return null;
    inbound.component = { customId, messageId };
  }

  return inbound;
}
