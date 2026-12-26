import { afterEach, beforeEach, describe, expect, it, vi, type Mock } from "vitest";
import type { ChatAlertDispatch, BotApiClient } from "@nocturne/bot";

interface MemoryState {
  connect(): Promise<void>;
  set(key: string, value: unknown): Promise<void>;
}

const held = vi.hoisted(() => ({
  state: null as MemoryState | null,
  bot: null as Promise<unknown> | null,
  credentials: [] as unknown[],
  fetchCredentials: undefined as unknown as Mock<(...args: unknown[]) => unknown>,
  apiBaseUrl: null as string | null,
  heartbeat: undefined as unknown as Mock<(...args: unknown[]) => unknown>,
  relayStatus: undefined as unknown as Mock<(...args: unknown[]) => unknown>,
  relaySend: undefined as unknown as Mock<(...args: unknown[]) => unknown>,
  telegramInitialize: undefined as unknown as Mock<(...args: unknown[]) => unknown>,
  freshStates: false,
  createState: undefined as unknown as () => MemoryState,
}));

// The bot's entry point and its state adapter load from the bot's own sources and dependencies,
// which need no build and no Postgres.
const paths = await vi.hoisted(async () => {
  const { createRequire } = await import("node:module");
  const { dirname, join } = await import("node:path");
  const { pathToFileURL } = await import("node:url");
  const botRoot = dirname(createRequire(import.meta.url).resolve("@nocturne/bot/package.json"));
  const entry = (name: string) => join(botRoot, "node_modules", name, "dist/index.js");
  return {
    bot: pathToFileURL(join(botRoot, "src/index.ts")).href,
    pg: entry("@chat-adapter/state-pg"),
    memory: pathToFileURL(entry("@chat-adapter/state-memory")).href,
    resend: entry("@resend/chat-sdk-adapter"),
    telegram: entry("@chat-adapter/telegram"),
  };
});

// Loaded once: each test resets the app's modules to get a bot that is not yet initialised, and the
// bot's sources are slow to load.
vi.mock("@nocturne/bot", () => (held.bot ??= import(/* @vite-ignore */ paths.bot)));
// The real adapter's peer may not be linked here. Like the real one, it fails to initialise without a key.
vi.mock(paths.resend, () => ({
  createResendAdapter: (config: { apiKey?: string }) => ({
    name: "resend",
    initialize: async () => {
      if (!config.apiKey && !process.env.RESEND_API_KEY)
        throw new Error("Resend API key is required.");
    },
  }),
}));
// The real adapter asks Telegram who the bot is when it initialises.
vi.mock(paths.telegram, () => ({
  createTelegramAdapter: (config: { botToken?: string }) => {
    if (!config.botToken && !process.env.TELEGRAM_BOT_TOKEN)
      throw new Error("botToken is required.");
    return {
      name: "telegram",
      initialize: (...args: unknown[]) => held.telegramInitialize(...args),
      disconnect: async () => {},
    };
  },
}));
vi.mock(paths.pg, () => ({
  createPostgresState: () => (held.freshStates ? held.createState() : held.state),
}));
vi.mock("./platform-credentials", () => ({
  fetchDecryptedPlatformCredentials: (...args: unknown[]) => held.fetchCredentials(...args),
}));
vi.mock("./state-url", () => ({ botPostgresUrl: () => "postgres://unused" }));
vi.mock("#lib/server/api-client-factory.js", () => ({
  getApiBaseUrl: () => held.apiBaseUrl,
  createServerApiClient: () => ({
    system: { heartbeat: (...args: unknown[]) => held.heartbeat(...args) },
    relayChat: {
      getRelayChatDiscord: (...args: unknown[]) => held.relayStatus(...args),
      sendRelayChatDiscord: (...args: unknown[]) => held.relaySend(...args),
    },
  }),
}));
vi.mock("#lib/server/instance-key.js", () => ({ getHashedInstanceKey: () => "hashed" }));

const WHATSAPP_SETTINGS = {
  category: "whatsapp",
  enabled: true,
  fields: {
    accessToken: "not-a-token",
    appSecret: "not-a-secret",
    phoneNumberId: "1000",
    verifyToken: "not-a-token",
  },
};

const TELEGRAM_SETTINGS = {
  category: "telegram",
  enabled: true,
  fields: { botToken: "not-a-token", webhookSecretToken: "not-a-secret" },
};

const THREAD_NUMBER = "61400000000";
const CURRENT_NUMBER = "61400000111";

function alert(): ChatAlertDispatch {
  return {
    deliveryId: "delivery-1",
    channelType: "whatsapp_dm",
    destination: THREAD_NUMBER,
    tenantSlug: "acme",
    payload: {
      tenantId: "11111111-1111-1111-1111-111111111111",
      excursionId: "33333333-3333-3333-3333-333333333333",
      ruleName: "Urgent low",
      subjectName: "Alex",
      glucoseValue: 54,
      readingTimestamp: "2026-11-26T03:00:00Z",
      severity: "critical",
    },
  } as ChatAlertDispatch;
}

describe("the bot an alert is delivered by", { timeout: 60_000 }, () => {
  let sent: { to?: string }[];
  let api: BotApiClient;
  const baseDomain = process.env.BASE_DOMAIN;

  beforeEach(async () => {
    vi.resetModules();
    process.env.BASE_DOMAIN = "nocturne.test";
    const { createMemoryState } = await import(/* @vite-ignore */ paths.memory);
    held.state = createMemoryState();
    held.createState = createMemoryState;
    held.freshStates = false;
    await held.state!.connect();
    // The user changed number: Meta reported it, so the route holds the new one and the thread the old one.
    await held.state!.set(`whatsapp:identity:route:1000:${THREAD_NUMBER}`, {
      phone: CURRENT_NUMBER,
    });

    held.credentials = [WHATSAPP_SETTINGS];
    held.fetchCredentials = vi.fn(async () => held.credentials);
    held.apiBaseUrl = null;
    held.heartbeat = vi.fn().mockResolvedValue(undefined);
    held.relayStatus = vi.fn().mockResolvedValue({});
    held.relaySend = vi.fn().mockResolvedValue({ ok: true, messageId: "900", channelId: "800" });
    held.telegramInitialize = vi.fn().mockResolvedValue(undefined);
    sent = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (_url: string, init?: { body?: string }) => {
        sent.push(JSON.parse(init?.body ?? "{}"));
        return new Response(JSON.stringify({ messages: [{ id: "wamid.out" }] }));
      })
    );
    api = {
      alerts: { markDelivered: vi.fn().mockResolvedValue(undefined), markFailed: vi.fn() },
    } as unknown as BotApiClient;
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
    vi.unstubAllEnvs();
    vi.unstubAllGlobals();
    if (baseDomain === undefined) delete process.env.BASE_DOMAIN;
    else process.env.BASE_DOMAIN = baseDomain;
  });

  it("sends the first alert after a restart, before any webhook, to the number the route holds now", async () => {
    const { startBot, handleBotDispatch } = await import("./index");
    startBot();

    await handleBotDispatch(alert(), api);

    expect(sent).toHaveLength(1);
    expect(sent[0].to).toBe(`+${CURRENT_NUMBER}`);
  });

  it("starts once however often it is asked to, and hands every caller the same bot", async () => {
    const { startBot, getBot } = await import("./index");
    const connect = vi.spyOn(held.state!, "connect");
    startBot();
    startBot();

    const bots = await Promise.all([getBot(), getBot(), getBot()]);

    expect(new Set(bots).size).toBe(1);
    expect(connect).toHaveBeenCalledTimes(1);
  });

  it("is never started by a request: one that arrives first only waits, then records the delivery failed without sending", async () => {
    const { handleBotDispatch, BOT_WAIT_MS } = await import("./index");
    const connect = vi.spyOn(held.state!, "connect");
    vi.spyOn(console, "error").mockImplementation(() => {});
    vi.useFakeTimers();

    const dispatched = handleBotDispatch(alert(), api);
    await vi.advanceTimersByTimeAsync(BOT_WAIT_MS);
    await dispatched;

    expect(held.fetchCredentials).not.toHaveBeenCalled();
    expect(connect).not.toHaveBeenCalled();
    expect(sent).toEqual([]);
    expect(api.alerts.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: "The bot is still starting",
      failure: "not_sent",
    });
  });

  it("records a dispatch that arrives while the bot is still starting as failed once the wait is over, with the error text, and does not reject", async () => {
    const { startBot, handleBotDispatch, BOT_WAIT_MS } = await import("./index");
    vi.spyOn(held.state!, "connect").mockReturnValue(new Promise(() => {}));
    const error = vi.spyOn(console, "error").mockImplementation(() => {});
    vi.useFakeTimers();
    startBot();

    let settled = false;
    const dispatched = handleBotDispatch(alert(), api).then(() => (settled = true));
    await vi.advanceTimersByTimeAsync(BOT_WAIT_MS - 1);
    expect(settled).toBe(false);
    expect(api.alerts.markFailed).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    await dispatched;

    expect(api.alerts.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: "The bot is still starting",
      failure: "not_sent",
    });
    expect(error).toHaveBeenCalled();
    expect(api.alerts.markDelivered).not.toHaveBeenCalled();
    expect(sent).toEqual([]);
  });

  it("is in flight while it waits for the bot, so a stop records it failed with the stop's error", async () => {
    const { handleBotDispatch } = await import("./index");
    const { drainDeliveries, STOPPED_BEFORE_CONFIRMED } = await import("./in-flight-deliveries");
    vi.spyOn(console, "error").mockImplementation(() => {});
    vi.useFakeTimers();

    void handleBotDispatch(alert(), api);
    const drained = drainDeliveries(1_000);
    await vi.advanceTimersByTimeAsync(1_000);
    await drained;

    expect(api.alerts.markFailed).toHaveBeenCalledExactlyOnceWith("delivery-1", {
      error: STOPPED_BEFORE_CONFIRMED,
    });
  });

  it("is no longer in flight once it has been sent, so a stop leaves it as delivered", async () => {
    const { startBot, handleBotDispatch } = await import("./index");
    const { drainDeliveries } = await import("./in-flight-deliveries");
    startBot();

    await handleBotDispatch(alert(), api);
    await drainDeliveries(1_000);

    expect(api.alerts.markDelivered).toHaveBeenCalledOnce();
    expect(api.alerts.markFailed).not.toHaveBeenCalled();
  });

  it("leaves a sent alert whose report is still under way out of what a stop records as failed", async () => {
    const { startBot, handleBotDispatch } = await import("./index");
    const { drainDeliveries } = await import("./in-flight-deliveries");
    startBot();
    const reporting = new Promise<void>((resolve) => {
      vi.mocked(api.alerts.markDelivered).mockImplementation(() => {
        resolve();
        return new Promise(() => {});
      });
    });

    void handleBotDispatch(alert(), api);
    await reporting;
    await drainDeliveries(10);

    expect(api.alerts.markFailed).not.toHaveBeenCalled();
  });

  it("does not reject when recording the failure fails too", async () => {
    const { handleBotDispatch, BOT_WAIT_MS } = await import("./index");
    vi.spyOn(console, "error").mockImplementation(() => {});
    (api.alerts.markFailed as Mock).mockRejectedValue(new Error("API unreachable"));
    vi.useFakeTimers();

    const dispatched = handleBotDispatch(alert(), api);
    await vi.advanceTimersByTimeAsync(BOT_WAIT_MS + 5 * 60_000);

    await expect(dispatched).resolves.toBeUndefined();
  });

  it("records the failure again when the API did not take it, also from a stop", async () => {
    const { handleBotDispatch, BOT_WAIT_MS } = await import("./index");
    const { drainDeliveries } = await import("./in-flight-deliveries");
    vi.spyOn(console, "error").mockImplementation(() => {});
    (api.alerts.markFailed as Mock).mockRejectedValueOnce(new Error("API restarting"));
    vi.useFakeTimers();
    const failure = { error: "The bot is still starting", failure: "not_sent" };

    const dispatched = handleBotDispatch(alert(), api);
    await vi.advanceTimersByTimeAsync(BOT_WAIT_MS);
    expect(api.alerts.markFailed).toHaveBeenCalledTimes(1);
    const drained = drainDeliveries(0);
    await vi.advanceTimersByTimeAsync(0);
    await drained;
    expect(api.alerts.markFailed).toHaveBeenLastCalledWith("delivery-1", failure);
    await vi.advanceTimersByTimeAsync(1_000);
    await dispatched;

    expect((api.alerts.markFailed as Mock).mock.calls).toEqual([
      ["delivery-1", failure],
      ["delivery-1", failure],
      ["delivery-1", failure],
    ]);
  });

  it("tries again from the start-up chain after a start that failed, rather than hand out the failure for ever", async () => {
    const { startBot, getBot } = await import("./index");
    vi.spyOn(held.state!, "connect").mockRejectedValueOnce(new Error("connect ECONNREFUSED"));
    vi.spyOn(console, "error").mockImplementation(() => {});
    vi.useFakeTimers();

    startBot();
    await vi.advanceTimersByTimeAsync(60_000);

    await expect(getBot()).resolves.toBeDefined();
  });

  it("waits longer after each failed start, up to a bound", async () => {
    const { startBot } = await import("./index");
    const connect = vi
      .spyOn(held.state!, "connect")
      .mockRejectedValue(new Error("connect ECONNREFUSED"));
    vi.spyOn(console, "error").mockImplementation(() => {});
    vi.useFakeTimers();

    startBot();
    await vi.advanceTimersByTimeAsync(0);
    expect(connect).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(1_999);
    expect(connect).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(connect).toHaveBeenCalledTimes(2);
    await vi.advanceTimersByTimeAsync(3_999);
    expect(connect).toHaveBeenCalledTimes(2);
    await vi.advanceTimersByTimeAsync(1);
    expect(connect).toHaveBeenCalledTimes(3);

    await vi.advanceTimersByTimeAsync(10 * 60_000);
    const before = connect.mock.calls.length;
    await vi.advanceTimersByTimeAsync(60_000);
    expect(connect.mock.calls.length - before).toBe(1);
  });

  it("starts the heartbeat outside the request that asks for the bot", async () => {
    const { AsyncLocalStorage } = await import("node:async_hooks");
    const request = new AsyncLocalStorage<string>();
    held.apiBaseUrl = "http://api.test";
    const intervals: (string | undefined)[] = [];
    vi.spyOn(globalThis, "setInterval").mockImplementation((() => {
      intervals.push(request.getStore());
      return 0;
    }) as never);
    const { startBot, getBot } = await import("./index");

    startBot();
    await request.run("request", () => getBot());

    expect(intervals).toEqual([undefined]);
  });

  it("delivers an alert on WhatsApp when Resend is enabled with no API key, and reports only WhatsApp as running", async () => {
    held.apiBaseUrl = "http://api.test";
    held.credentials = [
      WHATSAPP_SETTINGS,
      { category: "resend", enabled: true, fields: { fromAddress: "alerts@nocturne.test" } },
    ];
    vi.spyOn(globalThis, "setInterval").mockImplementation((() => 0) as never);
    const { startBot, handleBotDispatch } = await import("./index");
    startBot();

    await handleBotDispatch(alert(), api);

    expect(sent).toHaveLength(1);
    expect(held.heartbeat).toHaveBeenCalledWith({ platforms: ["whatsapp"], service: "bot" });
  });

  it.each([
    ["no API URL is configured", null, undefined],
    ["an API URL is configured", "http://api.test", { platforms: ["whatsapp"], service: "bot" }],
  ])(
    "tries again from the start-up chain when the platform settings could not be read and %s",
    async (_label, apiBaseUrl, heartbeat) => {
      held.apiBaseUrl = apiBaseUrl;
      held.fetchCredentials
        .mockRejectedValueOnce(new Error("connect ECONNREFUSED"))
        .mockResolvedValue([WHATSAPP_SETTINGS]);
      const connect = vi.spyOn(held.state!, "connect");
      vi.spyOn(console, "error").mockImplementation(() => {});
      const { startBot, getBot } = await import("./index");
      const { runningPlatforms } = await import("@nocturne/bot");
      vi.useFakeTimers();

      startBot();
      await vi.advanceTimersByTimeAsync(0);
      expect(connect).not.toHaveBeenCalled();
      await vi.advanceTimersByTimeAsync(2_000);

      expect(runningPlatforms(await getBot())).toEqual(["whatsapp"]);
      expect(held.heartbeat.mock.calls.at(-1)?.[0]).toEqual(heartbeat);
    }
  );

  it("starts from the environment when no API is configured to ask", async () => {
    held.fetchCredentials.mockResolvedValue(null);
    vi.stubEnv("WHATSAPP_ACCESS_TOKEN", "not-a-token");
    vi.stubEnv("WHATSAPP_APP_SECRET", "not-a-secret");
    vi.stubEnv("WHATSAPP_PHONE_NUMBER_ID", "1000");
    vi.stubEnv("WHATSAPP_VERIFY_TOKEN", "not-a-token");
    const { startBot, getBot } = await import("./index");
    const { runningPlatforms } = await import("@nocturne/bot");

    startBot();

    expect(runningPlatforms(await getBot())).toEqual(["whatsapp"]);
  });

  it("reports no platform running to the API when none could start", async () => {
    held.apiBaseUrl = "http://api.test";
    held.credentials = [];
    vi.spyOn(globalThis, "setInterval").mockImplementation((() => 0) as never);
    const { startBot, getBot } = await import("./index");

    startBot();
    await getBot();

    expect(held.heartbeat).toHaveBeenCalledExactlyOnceWith({ platforms: [], service: "bot" });
  });

  it("does not start, and does not retry, without a BASE_DOMAIN to link with", async () => {
    delete process.env.BASE_DOMAIN;
    const error = vi.spyOn(console, "error").mockImplementation(() => {});
    const { startBot } = await import("./index");
    vi.useFakeTimers();

    startBot();
    await vi.advanceTimersByTimeAsync(10 * 60_000);

    expect(error).toHaveBeenCalledOnce();
    expect(held.fetchCredentials).not.toHaveBeenCalled();
  });

  describe("a platform whose adapter fails to initialise", () => {
    beforeEach(() => {
      held.credentials = [WHATSAPP_SETTINGS, TELEGRAM_SETTINGS];
      held.freshStates = true;
      vi.spyOn(console, "error").mockImplementation(() => {});
      vi.spyOn(console, "warn").mockImplementation(() => {});
    });

    it("is tried again by a new bot that replaces the first once it runs more platforms, and the first is shut down", async () => {
      held.apiBaseUrl = "http://api.test";
      held.telegramInitialize.mockRejectedValueOnce(new Error("getMe timed out"));
      const secondTelegram = Promise.withResolvers<void>();
      held.telegramInitialize.mockReturnValueOnce(secondTelegram.promise);
      const { startBot, getBot } = await import("./index");
      const { runningPlatforms } = await import("@nocturne/bot");
      vi.useFakeTimers();

      startBot();
      await vi.advanceTimersByTimeAsync(0);
      const first = await getBot();
      const shutdown = vi.spyOn(first, "shutdown");
      expect(runningPlatforms(first)).toEqual(["whatsapp"]);
      expect(held.heartbeat).toHaveBeenLastCalledWith({ platforms: ["whatsapp"], service: "bot" });

      await vi.advanceTimersByTimeAsync(2_000);
      expect(held.telegramInitialize).toHaveBeenCalledTimes(2);
      expect(await getBot()).toBe(first);
      expect(shutdown).not.toHaveBeenCalled();

      secondTelegram.resolve();
      await vi.advanceTimersByTimeAsync(0);

      const second = await getBot();
      expect(second).not.toBe(first);
      expect(runningPlatforms(second).sort()).toEqual(["telegram", "whatsapp"]);
      expect(held.heartbeat).toHaveBeenLastCalledWith({
        platforms: expect.arrayContaining(["telegram", "whatsapp"]),
        service: "bot",
      });
      await first.getState().set("written-after-the-swap", true);
      expect(shutdown).not.toHaveBeenCalled();

      await vi.advanceTimersByTimeAsync(59_999);
      expect(shutdown).not.toHaveBeenCalled();
      await vi.advanceTimersByTimeAsync(1);
      expect(shutdown).toHaveBeenCalledOnce();
    });

    it("serves a dispatch through the first bot while the new one is still starting", async () => {
      held.telegramInitialize.mockRejectedValueOnce(new Error("getMe timed out"));
      held.telegramInitialize.mockReturnValueOnce(new Promise(() => {}));
      const { startBot, getBot, handleBotDispatch } = await import("./index");
      vi.useFakeTimers();

      startBot();
      await vi.advanceTimersByTimeAsync(2_000);
      expect(held.telegramInitialize).toHaveBeenCalledTimes(2);
      await handleBotDispatch(alert(), api);

      expect(sent).toHaveLength(1);
      expect(await getBot()).toBeDefined();
    });

    it("is tried again no more once every platform runs, and the heartbeat has one interval", async () => {
      held.apiBaseUrl = "http://api.test";
      held.telegramInitialize.mockRejectedValueOnce(new Error("getMe timed out"));
      const { startBot } = await import("./index");
      vi.useFakeTimers();
      const interval = vi.spyOn(globalThis, "setInterval");

      startBot();
      await vi.advanceTimersByTimeAsync(2_000);
      expect(held.telegramInitialize).toHaveBeenCalledTimes(2);
      await vi.advanceTimersByTimeAsync(10 * 60_000);

      expect(held.telegramInitialize).toHaveBeenCalledTimes(2);
      expect(interval).toHaveBeenCalledTimes(1);
    });

    it("keeps the first bot when a new one runs no more platforms, shuts the new one down, and tries again", async () => {
      held.telegramInitialize.mockRejectedValue(new Error("getMe timed out"));
      const { createMemoryState } = await import(/* @vite-ignore */ paths.memory);
      const disconnects: Mock<() => Promise<void>>[] = [];
      held.createState = () => {
        const state = createMemoryState();
        disconnects.push(vi.spyOn(state as { disconnect(): Promise<void> }, "disconnect"));
        return state;
      };
      const { startBot, getBot } = await import("./index");
      vi.useFakeTimers();

      startBot();
      await vi.advanceTimersByTimeAsync(0);
      const first = await getBot();
      const shutdown = vi.spyOn(first, "shutdown");
      await vi.advanceTimersByTimeAsync(2_000);

      expect(disconnects).toHaveLength(2);
      expect(disconnects[1]).toHaveBeenCalledOnce();
      await vi.advanceTimersByTimeAsync(4_000);
      expect(held.telegramInitialize.mock.calls.length).toBeGreaterThanOrEqual(3);
      expect(disconnects[2]).toHaveBeenCalledOnce();
      await vi.advanceTimersByTimeAsync(10 * 60_000);

      expect(await getBot()).toBe(first);
      expect(shutdown).not.toHaveBeenCalled();
      expect(disconnects[0]).not.toHaveBeenCalled();
    });

    it("waits up to 15 minutes between tries, where a failed start waits no more than a minute", async () => {
      held.telegramInitialize.mockRejectedValue(new Error("getMe timed out"));
      const { startBot } = await import("./index");
      vi.useFakeTimers();

      startBot();
      const tries = () => held.telegramInitialize.mock.calls.length;
      await vi.advanceTimersByTimeAsync(2 * 60 * 60_000);
      const seen = tries();
      while (tries() === seen) await vi.advanceTimersByTimeAsync(1_000);
      const justTried = tries();

      await vi.advanceTimersByTimeAsync(14 * 60_000);
      expect(tries()).toBe(justTried);
      await vi.advanceTimersByTimeAsync(60_000);
      expect(tries()).toBe(justTried + 1);
    });

    it("is not tried again when it was left out for a credential no retry can supply", async () => {
      vi.stubEnv("TELEGRAM_BOT_TOKEN", "");
      held.credentials = [WHATSAPP_SETTINGS, { category: "telegram", enabled: true, fields: {} }];
      const { startBot, getBot } = await import("./index");
      const { runningPlatforms } = await import("@nocturne/bot");
      vi.useFakeTimers();

      startBot();
      await vi.advanceTimersByTimeAsync(10 * 60_000);

      expect(runningPlatforms(await getBot())).toEqual(["whatsapp"]);
      expect(held.fetchCredentials).toHaveBeenCalledTimes(1);
    });
  });
  describe("Discord through Nocturne Relay", () => {
    const RELAY_APPLICATION = "1100000000000000001";
    const DM = "discord:@me:relay-user-1200000000000000001";

    beforeEach(() => {
      held.apiBaseUrl = "http://api.test";
      held.freshStates = true;
      vi.spyOn(console, "info").mockImplementation(() => {});
      vi.spyOn(console, "warn").mockImplementation(() => {});
    });

    it("runs when the relay offers it and no Discord bot is set up here, and is reported as relayed", async () => {
      held.relayStatus.mockResolvedValue({ applicationId: RELAY_APPLICATION });
      vi.spyOn(globalThis, "setInterval").mockImplementation((() => 0) as never);
      const { startBot, getBot } = await import("./index");
      const { runningPlatforms, relayedPlatforms } = await import("@nocturne/bot");

      startBot();
      const bot = await getBot();

      expect(runningPlatforms(bot).sort()).toEqual(["discord", "whatsapp"]);
      expect(relayedPlatforms(bot)).toEqual(["discord"]);
      expect(held.heartbeat).toHaveBeenCalledWith({
        platforms: expect.arrayContaining(["discord", "whatsapp"]),
        relayPlatforms: ["discord"],
        service: "bot",
      });
    });

    it("sends through the API, and a send the API does not answer is a relay fault", async () => {
      held.relayStatus.mockResolvedValue({ applicationId: RELAY_APPLICATION });
      vi.spyOn(globalThis, "setInterval").mockImplementation((() => 0) as never);
      const { startBot, getBot } = await import("./index");
      const { RelayDiscordError } = await import("@nocturne/bot");
      startBot();
      const adapter = (await getBot()).getAdapter("discord");

      await adapter.postMessage(DM, "Glucose is low");
      expect(held.relaySend).toHaveBeenCalledWith(
        expect.objectContaining({
          op: "message.create",
          to: { user: "1200000000000000001" },
          priority: "command",
        })
      );

      held.relaySend.mockRejectedValue(new Error("connect ECONNREFUSED"));
      const failed = adapter.postMessage(DM, "Glucose is low");
      await expect(failed).rejects.toBeInstanceOf(RelayDiscordError);
      await expect(failed).rejects.toMatchObject({ code: "api_unreachable", relayFault: true });
    });

    it("is left out while the API cannot say what the relay offers", async () => {
      held.relayStatus.mockRejectedValue(new Error("connect ECONNREFUSED"));
      vi.spyOn(globalThis, "setInterval").mockImplementation((() => 0) as never);
      const { startBot, getBot } = await import("./index");
      const { runningPlatforms } = await import("@nocturne/bot");

      startBot();

      expect(runningPlatforms(await getBot())).toEqual(["whatsapp"]);
    });

    it("starts at the next heartbeat after the relay first offers it, and stops when the offer goes", async () => {
      const { startBot, getBot } = await import("./index");
      const { relayedPlatforms, runningPlatforms } = await import("@nocturne/bot");
      vi.useFakeTimers();

      startBot();
      await vi.advanceTimersByTimeAsync(0);
      const first = await getBot();
      const firstShutdown = vi.spyOn(first, "shutdown");
      expect(relayedPlatforms(first)).toEqual([]);

      held.relayStatus.mockResolvedValue({ applicationId: RELAY_APPLICATION });
      await vi.advanceTimersByTimeAsync(60_000);
      const second = await getBot();
      expect(second).not.toBe(first);
      expect(relayedPlatforms(second)).toEqual(["discord"]);
      expect(held.heartbeat).toHaveBeenLastCalledWith(
        expect.objectContaining({ relayPlatforms: ["discord"] })
      );
      await vi.advanceTimersByTimeAsync(60_000);
      expect(firstShutdown).toHaveBeenCalledOnce();
      expect(await getBot()).toBe(second);

      held.relayStatus.mockResolvedValue({});
      await vi.advanceTimersByTimeAsync(60_000);
      const third = await getBot();
      expect(third).not.toBe(second);
      expect(runningPlatforms(third)).toEqual(["whatsapp"]);
      expect(held.heartbeat).toHaveBeenLastCalledWith({ platforms: ["whatsapp"], service: "bot" });
    });

    it("keeps the bot when the API cannot say what the relay offers at a heartbeat", async () => {
      held.relayStatus.mockResolvedValue({ applicationId: RELAY_APPLICATION });
      const { startBot, getBot } = await import("./index");
      const { relayedPlatforms } = await import("@nocturne/bot");
      vi.useFakeTimers();

      startBot();
      await vi.advanceTimersByTimeAsync(0);
      const first = await getBot();
      held.relayStatus.mockRejectedValue(new Error("connect ECONNREFUSED"));
      await vi.advanceTimersByTimeAsync(3 * 60_000);

      expect(await getBot()).toBe(first);
      expect(relayedPlatforms(first)).toEqual(["discord"]);
    });

    it("starts at the next heartbeat when the stored settings could not be read while the relay offered it", async () => {
      held.relayStatus.mockResolvedValue({ applicationId: RELAY_APPLICATION });
      held.fetchCredentials = vi.fn(async () => null);
      const { startBot, getBot } = await import("./index");
      const { relayedPlatforms } = await import("@nocturne/bot");
      vi.useFakeTimers();

      startBot();
      await vi.advanceTimersByTimeAsync(0);
      const first = await getBot();
      expect(relayedPlatforms(first)).toEqual([]);

      held.fetchCredentials = vi.fn(async () => held.credentials);
      await vi.advanceTimersByTimeAsync(60_000);
      const second = await getBot();

      expect(second).not.toBe(first);
      expect(relayedPlatforms(second)).toEqual(["discord"]);
    });

    it("is not used when this instance has its own Discord bot", async () => {
      held.relayStatus.mockResolvedValue({ applicationId: RELAY_APPLICATION });
      held.credentials = [WHATSAPP_SETTINGS, { category: "discord", enabled: false, fields: {} }];
      vi.spyOn(globalThis, "setInterval").mockImplementation((() => 0) as never);
      const { startBot, getBot } = await import("./index");
      const { relayedPlatforms } = await import("@nocturne/bot");

      startBot();

      expect(relayedPlatforms(await getBot())).toEqual([]);
    });
  });
});
