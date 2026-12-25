import { describe, expect, it, vi } from "vitest";
import type { Chat, SlashCommandEvent } from "chat";
import { cardFields } from "../cards/card.test-utils.js";
import { runWithContext } from "../lib/request-context.js";
import type { BotApiClient } from "../types.js";
import { registerGlucoseCommands } from "./glucose.js";

vi.mock("../lib/logger.js", () => ({
  createLogger: () => ({ info: vi.fn(), warn: vi.fn(), error: vi.fn(), debug: vi.fn() }),
}));

const LINK = {
  id: "link-home",
  tenantId: "11111111-1111-1111-1111-111111111111",
  tenantSlug: "home-clinic",
  nocturneUserId: "nocturne-user-home",
  label: "home",
  displayName: "HOME",
  isDefault: true,
};

async function askGlucose(getLinkDisplay: () => Promise<unknown>) {
  const commands = new Map<string, (event: SlashCommandEvent) => Promise<void>>();
  registerGlucoseCommands({
    onSlashCommand: (name: string, fn: (event: SlashCommandEvent) => Promise<void>) => {
      commands.set(name, fn);
    },
  } as unknown as Chat);
  const post = vi.fn().mockResolvedValue({ id: "platform-message-1" });
  const reading = { mgdl: 54, direction: "SingleDown", mills: Date.now() };
  const context = {
    unscopedApi: {
      directory: { resolve: vi.fn().mockResolvedValue([LINK]) },
    } as unknown as BotApiClient,
    scopedApiFactory: () =>
      ({
        sensorGlucose: { getTrusted: vi.fn().mockResolvedValue({ data: [reading] }) },
        directory: { getLinkDisplay },
      }) as unknown as BotApiClient,
    resolvedTenantSlug: null,
    resolvedLink: null,
  };

  await runWithContext(context, () =>
    commands.get("/bg")!({
      adapter: { name: "discord" },
      channel: { post, postEphemeral: vi.fn() },
      command: "/bg",
      text: "",
      user: { userId: "discord-user-1", fullName: "Sam Tester" },
    } as unknown as SlashCommandEvent)
  );
  return cardFields(post.mock.calls[0]?.[0]);
}

describe("/bg command", () => {
  it("answers in the units of the member who asks", async () => {
    const getLinkDisplay = vi.fn().mockResolvedValue({ glucoseUnits: "Mmol" });

    expect(await askGlucose(getLinkDisplay)).toContain("BG: 3.0 mmol/L v");
    expect(getLinkDisplay).toHaveBeenCalledExactlyOnceWith(
      "link-home",
      "discord",
      "discord-user-1"
    );
  });

  it("answers in mg/dL when their units cannot be read", async () => {
    const answer = await askGlucose(() => Promise.reject(new Error("API restarting")));

    expect(answer).toContain("BG: 54 mg/dL v");
  });
});
