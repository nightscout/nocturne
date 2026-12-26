import { describe, expect, it } from "vitest";
import { platformName } from "./display-names.js";
import { PLATFORMS, channelTarget, defaultLinkSetting, resolvePlatforms } from "./registry.js";

describe("the platform registry", () => {
  it("delivers each alert channel type on one platform", () => {
    const types = PLATFORMS.flatMap((p) => Object.keys(p.channelTypes));

    expect(new Set(types).size).toBe(types.length);
    expect(channelTarget("telegram_group")).toMatchObject({
      platform: { name: "telegram" },
      kind: "channel",
    });
    expect(channelTarget("resend_email")).toMatchObject({
      platform: { name: "resend" },
      kind: "direct",
    });
    expect(channelTarget("webhook")).toBeUndefined();
  });

  it("names a platform as its users know it, and an unknown one by its adapter name", () => {
    expect(platformName("whatsapp")).toBe("WhatsApp");
    expect(platformName("matrix")).toBe("Matrix");
    expect(PLATFORMS.map((p) => platformName(p.name))).toEqual(PLATFORMS.map((p) => p.displayName));
  });

  it("points to the default-link setting on every platform that takes commands, and on no other", () => {
    const pointed = PLATFORMS.filter((p) =>
      defaultLinkSetting(p.name)?.includes("Settings → Integrations → Chat accounts")
    );

    expect(pointed.map((p) => p.name)).toEqual(["discord", "slack", "telegram", "whatsapp"]);
    expect(defaultLinkSetting("resend")).toBeNull();
    expect(defaultLinkSetting("matrix")).toBeNull();
  });

  it("takes Meta's GET verification only on the WhatsApp webhook", () => {
    expect(Object.fromEntries(PLATFORMS.map((p) => [p.name, p.webhookMethods]))).toEqual({
      discord: ["POST"],
      slack: ["POST"],
      telegram: ["POST"],
      whatsapp: ["GET", "POST"],
      resend: ["POST"],
    });
  });

  it("takes commands typed in a direct message only on WhatsApp", () => {
    expect(PLATFORMS.filter((p) => p.commands === "typed").map((p) => p.name)).toEqual([
      "whatsapp",
    ]);
  });
});

describe("resolvePlatforms", () => {
  const env = { TELEGRAM_BOT_TOKEN: "env-token", DISCORD_BOT_TOKEN: "env-token" };

  it("runs a platform with its stored settings", () => {
    const platforms = resolvePlatforms(
      [
        {
          category: "telegram",
          enabled: true,
          fields: { botToken: "stored", webhookSecretToken: "secret" },
        },
      ],
      env
    );

    expect(platforms.telegram).toEqual({
      enabled: true,
      botToken: "stored",
      webhookSecretToken: "secret",
    });
  });

  it("turns off a platform whose stored settings are disabled, whatever the environment holds", () => {
    expect(
      resolvePlatforms([{ category: "telegram", enabled: false, fields: {} }], env).telegram
    ).toBe(false);
  });

  it("runs a platform with no stored settings when the environment configures it", () => {
    const platforms = resolvePlatforms([{ category: "telegram", enabled: true, fields: {} }], env);

    expect(platforms.discord).toBe(true);
    expect(platforms.slack).toBe(false);
  });

  it("leaves Resend off when it is enabled with no API key in the settings or the environment", () => {
    const resend = {
      category: "resend",
      enabled: true,
      fields: { fromAddress: "alerts@nocturne.test" },
    };

    expect(resolvePlatforms([resend], env).resend).toBe(false);
    expect(resolvePlatforms([resend], { ...env, RESEND_API_KEY: "" }).resend).toBe(false);
  });

  it("runs Resend with an API key from the settings or from the environment", () => {
    const fields = { fromAddress: "alerts@nocturne.test" };
    const stored = { category: "resend", enabled: true, fields: { ...fields, apiKey: "stored" } };

    expect(resolvePlatforms([stored], env).resend).toMatchObject({ apiKey: "stored" });
    expect(
      resolvePlatforms([{ ...stored, fields }], { ...env, RESEND_API_KEY: "env-key" }).resend
    ).toMatchObject({
      fromAddress: "alerts@nocturne.test",
    });
  });

  it("reads every platform from the environment when the stored settings could not be read", () => {
    expect(resolvePlatforms(null, env)).toEqual({
      discord: true,
      slack: false,
      telegram: true,
      whatsapp: false,
      resend: false,
    });
  });

  describe("with Discord offered through Nocturne Relay", () => {
    const relay = {
      discord: { applicationId: "1100000000000000001", send: async () => ({ ok: true }) },
    };

    it("runs Discord through the relay when nothing here configures it", () => {
      expect(resolvePlatforms([], {}, relay).discord).toEqual({ relay: relay.discord });
    });

    it("keeps Discord on the server's own bot when the environment configures one", () => {
      expect(resolvePlatforms([], env, relay).discord).toBe(true);
    });

    it("keeps Discord on the stored bot, and off when the stored settings turn it off", () => {
      const stored = {
        category: "discord",
        enabled: true,
        fields: { botToken: "t", publicKey: "k", applicationId: "a" },
      };

      expect(resolvePlatforms([stored], {}, relay).discord).toMatchObject({ botToken: "t" });
      expect(resolvePlatforms([{ ...stored, enabled: false }], {}, relay).discord).toBe(false);
    });

    it("does not use the relay when the stored settings could not be read", () => {
      expect(resolvePlatforms(null, {}, relay).discord).toBe(false);
    });

    it("offers the relay to no platform it does not carry", () => {
      expect(resolvePlatforms([], {}, { ...relay, telegram: relay.discord }).telegram).toBe(false);
    });
  });
});
