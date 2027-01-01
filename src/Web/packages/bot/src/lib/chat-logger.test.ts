import { createHmac } from "node:crypto";
import { Writable } from "node:stream";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import pg from "pg";
import winston from "winston";
import type { Adapter } from "chat";
import { createBot } from "../bot.js";
import { RelayDiscordAdapter } from "../adapters/relay-discord.js";
import { PLATFORMS } from "../platforms/registry.js";
import type { PlatformCredentials } from "../platforms/platform.js";
import { createBotState } from "./bot-state.js";
import { createChatLogger } from "./chat-logger.js";
import { createLogger } from "./logger.js";

const DELIVERY = "018f2a1b-3c4d-7000-8000-123456789012";

let written = "";
const consoleLines: unknown[][] = [];
const transport = new winston.transports.Stream({
  stream: new Writable({
    write(chunk: Buffer, _encoding, done) {
      written += chunk.toString();
      done();
    },
  }),
});

beforeEach(() => {
  written = "";
  consoleLines.length = 0;
  const logger = createLogger();
  for (const existing of logger.transports) existing.silent = existing !== transport;
  logger.add(transport);
  for (const level of ["info", "warn", "error", "log"] as const)
    vi.spyOn(console, level).mockImplementation((...line) => void consoleLines.push(line));
});

afterEach(() => {
  createLogger().remove(transport);
  vi.unstubAllGlobals();
  vi.unstubAllEnvs();
  vi.restoreAllMocks();
});

const CREDENTIALS: Record<string, PlatformCredentials> = {
  discord: { enabled: true, botToken: "t", publicKey: "a".repeat(64), applicationId: "app" },
  slack: { enabled: true, botToken: "xoxb-t", signingSecret: "s" },
  telegram: { enabled: true, botToken: "1:t", webhookSecretToken: "w" },
  whatsapp: {
    enabled: true,
    accessToken: "t",
    appSecret: "s",
    phoneNumberId: "7001002003",
    verifyToken: "v",
  },
};

const adapterOf = (name: string): Adapter => {
  const platform = PLATFORMS.find((p) => p.name === name);
  if (!platform) throw new Error(`no platform ${name}`);
  return platform.createAdapter(CREDENTIALS[name]);
};

const refuseEverything = (answer: object) =>
  vi.stubGlobal(
    "fetch",
    vi.fn(async () => Response.json(answer, { status: 400 }))
  );

describe("a chat adapter's own log", () => {
  it("does not name the channel of a request that Discord refused", async () => {
    refuseEverything({ message: "Unknown Channel" });

    await expect(
      adapterOf("discord").postMessage("discord:@me:998877665544332211", "x")
    ).rejects.toThrow();

    expect(written).toContain("[discord] Discord API error");
    expect(written).toContain("/channels/(destination)/messages");
    expect(written).not.toContain("998877665544332211");
    expect(consoleLines).toEqual([]);
  });

  const withFile = { markdown: "x", files: [{ data: Buffer.from("x"), filename: "x.txt" }] };
  it.each([
    ["with text", "x", "998877665544332211", "(destination)"],
    ["with a file", withFile, "998877665544332211", "(destination)"],
    ["with text from a bot whose id is wrong", "x", "my-bot", "my-bot"],
  ])(
    "does not write the token of an interaction that Discord refused an answer to, %s",
    async (_, message, applicationId, shownId) => {
      refuseEverything({ message: "Unknown interaction" });
      const platform = PLATFORMS.find((p) => p.name === "discord")!;
      const discord = platform.createAdapter({
        ...CREDENTIALS["discord"]!,
        applicationId,
      });
      const context = {
        channelId: "discord:@me:112233445566778899",
        interactionToken: "s3cret-token",
        initialResponseSent: false,
      };

      await expect(
        Reflect.get(discord, "requestContext").run({ slashCommand: context }, () =>
          discord.postMessage("discord:@me:112233445566778899", message)
        )
      ).rejects.toThrow();
      await expect(
        Reflect.get(discord, "requestContext").run({ slashCommand: context }, () =>
          discord.postMessage("discord:@me:112233445566778899", message)
        )
      ).rejects.toThrow();

      expect(written).toContain("[discord] Discord interaction API error");
      expect(written).toContain(`/webhooks/${shownId}/{token}/messages/@original`);
      expect(written).toContain(`/webhooks/${shownId}/{token}?wait=true`);
      expect(written).toContain("PATCH");
      expect(written).not.toContain("s3cret");
      expect(consoleLines).toEqual([]);
    }
  );

  it("does not name a short Telegram chat, also where the error quotes it", async () => {
    refuseEverything({ ok: false, error_code: 400, description: "no chat 7654321" });

    const tasks: Promise<unknown>[] = [];
    const telegram = adapterOf("telegram");

    Reflect.get(telegram, "startTypingForPrivateMessage").call(
      telegram,
      { chat: { id: 7654321, type: "private" } },
      "telegram:7654321",
      { waitUntil: (task: Promise<unknown>) => tasks.push(task) }
    );
    await Promise.all(tasks);

    expect(written).toContain("[telegram] Failed to send Telegram typing action");
    expect(written).toContain("no chat (destination)");
    expect(written).not.toContain("7654321");
    expect(consoleLines).toEqual([]);
  });

  it("does not name the number of a WhatsApp user", async () => {
    refuseEverything({ error: { message: "no user +15550001111", code: 100 } });

    await expect(
      Reflect.get(adapterOf("whatsapp"), "graphApiRequest").call(
        adapterOf("whatsapp"),
        "/7001002003/messages",
        {}
      )
    ).rejects.toThrow();

    expect(written).toContain("[whatsapp] WhatsApp API error");
    expect(written).toContain("no user (destination)");
    expect(written).not.toMatch(/15550001111|7001002003/);
    expect(consoleLines).toEqual([]);
  });

  it.each(["discord", "slack", "telegram", "whatsapp"])(
    "of %s goes to the bot's log, also when the environment holds the credentials",
    (name) => {
      for (const [key, value] of Object.entries({
        DISCORD_BOT_TOKEN: "t",
        DISCORD_PUBLIC_KEY: "a".repeat(64),
        DISCORD_APPLICATION_ID: "app",
        SLACK_BOT_TOKEN: "xoxb-t",
        SLACK_SIGNING_SECRET: "s",
        TELEGRAM_BOT_TOKEN: "1:t",
        WHATSAPP_ACCESS_TOKEN: "t",
        WHATSAPP_APP_SECRET: "s",
        WHATSAPP_PHONE_NUMBER_ID: "1",
        WHATSAPP_VERIFY_TOKEN: "v",
      }))
        vi.stubEnv(key, value);
      const platform = PLATFORMS.find((p) => p.name === name)!;

      for (const adapter of [platform.createAdapter(undefined), adapterOf(name)]) {
        written = "";
        Reflect.get(adapter, "logger").warn("Could not fetch channel info", {
          channelId: "C0S3CRET1",
        });
        expect(written).toContain(`[${name}] Could not fetch channel info`);
        expect(written).not.toContain("C0S3CRET1");
      }
      expect(consoleLines).toEqual([]);
    }
  );

  it("of Slack's client goes to the bot's log", () => {
    const client: unknown = Reflect.get(adapterOf("slack"), "_client");
    const logger = Reflect.get(Object(client), "logger");

    logger.warn("http request failed", "s3cret@mail.example");

    expect(written).toContain("[slack client] http request failed");
    expect(written).not.toContain("s3cret");
    expect(consoleLines).toEqual([]);
  });

  it.each(["postgres://s3cret@localhost/none", new pg.Pool()])(
    "of the state store goes to the bot's log",
    (source) => {
      Reflect.get(createBotState(source), "logger").error("Postgres connect failed");

      expect(written).toContain("[state] Postgres connect failed");
      expect(consoleLines).toEqual([]);
    }
  );

  it("of Discord through the relay goes to the bot's log", () => {
    const discord = PLATFORMS.find((p) => p.name === "discord")!;
    const adapter = discord.createRelayAdapter({ applicationId: "app", send: vi.fn() });

    expect(adapter).toBeInstanceOf(RelayDiscordAdapter);
    Reflect.get(adapter, "logger").warn("from the relay adapter");
    expect(written).toContain("[discord] from the relay adapter");
  });

  it("of the chat library goes to the bot's log", () => {
    const bot = createBot({
      platforms: { telegram: CREDENTIALS["telegram"] },
      postgresUrl: "postgres://localhost/none",
    });
    written = "";

    bot.getLogger("sub").error("Message processing error", {
      error: new Error("no thread 7654321"),
      threadId: "telegram:7654321",
    });

    expect(written).toContain("[chat sub] Message processing error");
    expect(written).toContain("no thread (destination)");
    expect(written).not.toContain("7654321");
    expect(consoleLines).toEqual([]);
  });

  it("leaves out the debug lines, which hold what people write", () => {
    const logger = createLogger();
    const level = logger.level;
    logger.level = "debug";
    createChatLogger("chat").debug("Incoming", { text: "private words" });
    logger.level = level;

    expect(written).toBe("");
  });
});

describe("what people write and read in a chat", () => {
  const WORDS = "private words";
  const call = (target: object, method: string, ...args: unknown[]): unknown =>
    Reflect.get(target, method).call(target, ...args);

  const expectLineWithoutWords = (line: string) => {
    expect(written).toContain(line);
    expect(written).not.toContain(WORDS);
    expect(consoleLines).toEqual([]);
  };

  it("is not logged when Slack refuses a card", async () => {
    const slack = adapterOf("slack");
    const client: object = Reflect.get(slack, "_client");
    Reflect.set(Reflect.get(client, "chat"), "postMessage", () =>
      Promise.reject(
        Object.assign(new Error("An API error occurred: invalid_blocks"), {
          code: "slack_webapi_platform_error",
          data: { error: "invalid_blocks", errors: ["must be a button [json-pointer:/blocks/0]"] },
        })
      )
    );

    await expect(
      slack.postMessage("slack:C0S3CRET1:1.2", {
        card: { type: "card", children: [{ type: "text", content: WORDS }] },
      })
    ).rejects.toThrow();

    expectLineWithoutWords("[slack] Slack rejected blocks (invalid_blocks)");
    expect(written).toContain("must be a button");
  });

  it("is not logged when a slash command fails", async () => {
    const bot = createBot({
      platforms: { telegram: CREDENTIALS["telegram"] },
      postgresUrl: "postgres://localhost/none",
    });
    const tasks: Promise<unknown>[] = [];

    call(
      bot,
      "processSlashCommand",
      {
        command: "/bg",
        text: WORDS,
        get adapter() {
          throw new Error("no adapter");
        },
      },
      { waitUntil: (task: Promise<unknown>) => tasks.push(task) }
    );
    await Promise.allSettled(tasks);

    expectLineWithoutWords("[chat] Slash command processing error");
    expect(written).toContain("/bg");
    expect(written).toContain("no adapter");
  });

  it("is not logged when WhatsApp sends JSON that is not valid", async () => {
    const body = `{"text":"${WORDS}"`;
    const signature = `sha256=${createHmac("sha256", "s").update(body).digest("hex")}`;

    await adapterOf("whatsapp").handleWebhook(
      new Request("https://bot.example/", {
        method: "POST",
        headers: { "x-hub-signature-256": signature, "content-type": "application/json" },
        body,
      })
    );

    expectLineWithoutWords("[whatsapp] WhatsApp webhook invalid JSON");
    expect(written).toContain("application/json");
  });

  it("is not logged when Telegram refuses the format of a message", async () => {
    refuseEverything({ ok: false, error_code: 400, description: "can't parse entities" });

    await expect(
      adapterOf("telegram").postMessage("telegram:7654321", { markdown: `**${WORDS}**` })
    ).rejects.toThrow();

    expectLineWithoutWords("[telegram] Telegram markdown parse failed");
    expect(written).toContain("can't parse entities");
  });

  it("is not logged when Discord cannot verify a request", async () => {
    await adapterOf("discord").handleWebhook(
      new Request("https://bot.example/", {
        method: "POST",
        headers: { "x-signature-ed25519": "b".repeat(128), "x-signature-timestamp": "1" },
        body: WORDS,
      })
    );

    expectLineWithoutWords("[discord] Discord signature verification failed");
  });

  it("is not logged from the status text that WhatsApp cannot show", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => Response.json({ success: true }))
    );
    const whatsapp = adapterOf("whatsapp");
    Reflect.set(whatsapp, "resolveTypingTargetMessageId", async () => "m");

    await whatsapp.startTyping("whatsapp:7001002003:7654321", WORDS);

    expectLineWithoutWords("WhatsApp typing indicator ignores custom status text");
  });

  it.each([
    "blocks",
    "bodyPrefix",
    "bodyPreview",
    "content",
    "data",
    "emoji",
    "fallbackText",
    "filename",
    "initialText",
    "status",
    "text",
  ])("is not logged under %s", (name) => {
    createChatLogger("x").warn("m", { [name]: WORDS });

    expectLineWithoutWords(name);
  });

  it("is not logged from a whole event, a list, or a field with a new name", () => {
    createChatLogger("x").warn("m", {
      body: { event: { text: WORDS } },
      details: [{ text: WORDS }],
      newName: WORDS,
      newNames: [WORDS],
      attempts: 7,
    });
    createChatLogger("x").error("m", { text: WORDS }, { text: WORDS });

    expectLineWithoutWords("newName");
    expect(written).toContain("7");
  });

  it("leaves the answer of a server and the reason of a failure in the log", () => {
    createChatLogger("x").error("m", { body: "no such template", error: new Error("timed out") });
    createChatLogger("x").error("m", new Error("no route"));
    createChatLogger("x").error("m", "first", "second");
    createChatLogger("x").error("m", null);

    for (const kept of ["no such template", "timed out", "no route", "first", "second"])
      expect(written).toContain(kept);
  });
});

describe("the bot's log", () => {
  it("keeps the id of a delivery, with as many digits in a row as a phone number has", () => {
    createLogger().info(`Alert delivered for ${DELIVERY}`, { deliveryId: DELIVERY });

    expect(written.split(DELIVERY)).toHaveLength(3);
  });

  it("writes an error by its text, without the request it holds", () => {
    const refused = Object.assign(new Error("refused s3cret@mail.example"), {
      original: Object.assign(new Error("socket"), {
        config: { headers: { Authorization: "Bearer s3cret-token" } },
      }),
    });

    createLogger().error("Error handling /connect:", refused);
    createLogger().warn("While idle", { error: refused, nested: [{ error: refused }] });

    expect(written).toContain("Error handling /connect: refused (destination)");
    expect(written.match(/caused by Error: socket/g)?.length).toBeGreaterThanOrEqual(2);
    expect(written).not.toContain("s3cret");
  });

  it("takes an address out of a number, a list, and a field below another", () => {
    createLogger().warn("m", {
      chatId: 15550001111,
      list: ["s3cret@mail.example"],
      event: { userId: 4242424, text: "user 4242424" },
      status: 400,
    });
    createChatLogger("x").error("m", new Error("s3cret@mail.example"));
    createChatLogger("x").error("m", "to s3cret@mail.example");

    expect(written).toContain("400");
    expect(written).not.toMatch(/1555|s3cret|4242424/);
  });

  it("keeps what the server answered, but not an address in it", () => {
    const refused = Object.assign(new Error("An unexpected server error occurred."), {
      status: 503,
      response: '{"title":"Paused for s3cret@mail.example"}',
      headers: { authorization: "s3cret" },
    });

    createLogger().error("m", { error: refused });

    expect(written).toContain("status: 503");
    expect(written).toContain("Paused for (destination)");
    expect(written).not.toContain("s3cret");
  });

  it.each([
    "authorId",
    "authorUserId",
    "channel",
    "channelId",
    "conversationId",
    "droppedId",
    "installationId",
    "lockKey",
    "messageId",
    "threadId",
    "userId",
  ])("does not name the short id under %s, also where an error quotes it", (key) => {
    createLogger().error("m", { [key]: "7654321", error: new Error("no chat 7654321") });

    expect(written).toContain("no chat (destination)");
    expect(written).not.toContain("7654321");
  });

  it("does not name the chat in the id of a Telegram message", () => {
    createLogger().error("m", { messageId: "7654321:12", error: new Error("no chat 7654321") });

    expect(written).not.toContain("7654321");
  });

  it("keeps a date and the version in the path of a package", () => {
    createLogger().info("m", {
      at: new Date("2026-01-02T03:04:05Z"),
      path: ".pnpm/winston@3.18.3/node_modules",
    });

    expect(written).toContain("2026-01-02T03:04:05.000Z");
    expect(written).toContain(".pnpm/winston@3.18.3/node_modules");
  });

  it("does not throw on a line it cannot read, and does not write it", () => {
    const line = {
      get broken() {
        throw new Error("s3cret");
      },
    };

    expect(() => createLogger().error("m s3cret", { nested: line })).not.toThrow();
    expect(written).toContain("A log line could not be read");
    expect(written).not.toContain("s3cret");
  });

  it("writes a line that holds itself", () => {
    const held: Record<string, unknown> = { status: 400 };
    held["again"] = held;

    createLogger().warn("m", held);

    expect(written).toContain("(again)");
  });
});
