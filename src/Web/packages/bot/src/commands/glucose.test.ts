import { describe, expect, it, vi } from "vitest";
import { Direction, SensorRangeSide, type V4GlucoseReading } from "@nocturne/api-client";
import type { Chat, SlashCommandEvent } from "chat";
import { registerGlucoseCommands } from "./glucose.js";
import { runWithContext, type BotRequestContext } from "../lib/request-context.js";
import { cardFields } from "../cards/card.test-utils.js";
import { timeAgo } from "../lib/format.js";

vi.mock("../lib/logger.js", () => ({
  createLogger: () => ({ info: vi.fn(), warn: vi.fn(), error: vi.fn(), debug: vi.fn() }),
}));

const HOME = {
  id: "link-1",
  tenantId: "11111111-1111-1111-1111-111111111111",
  tenantSlug: "sleepy",
  nocturneUserId: "user-1",
  label: "home",
  displayName: "Home",
  isDefault: true,
};

/** What `command` posts for a linked member whom the site answers with `getLatest`. */
async function posted(
  command: string,
  getLatest: () => Promise<unknown>,
  getLinkDisplay: () => Promise<unknown> = async () => ({})
) {
  const handlers = new Map<string, (event: SlashCommandEvent) => Promise<void>>();
  registerGlucoseCommands({
    onSlashCommand: (name: string, handler: (event: SlashCommandEvent) => Promise<void>) =>
      handlers.set(name, handler),
  } as unknown as Chat);

  const post = vi.fn();
  const context = {
    unscopedApi: { directory: { resolve: vi.fn().mockResolvedValue([HOME]) } },
    scopedApiFactory: () => ({
      sensorGlucose: { getLatestAsLinkedMember: getLatest },
      directory: { getLinkDisplay },
    }),
    resolvedTenantSlug: null,
    resolvedLink: null,
  } as unknown as BotRequestContext;
  const event = {
    text: "",
    adapter: { name: "discord" },
    user: { userId: "chat-user-1" },
    channel: { post, postEphemeral: vi.fn() },
  } as unknown as SlashCommandEvent;

  await runWithContext(context, () => handlers.get(command)!(event));
  expect(post).toHaveBeenCalledOnce();
  return post.mock.calls[0]![0];
}

const read = (data: V4GlucoseReading | null) => ({ permitted: true, data });

describe.each(["/bg", "/glucose"])("%s", (command) => {
  it("posts the reading that the site gives the linked member", async () => {
    const mills = Date.now() - 4 * 60_000;
    const current: V4GlucoseReading = { sgv: 112, mills, direction: Direction.FortyFiveUp };

    const card = await posted(command, async () => read(current));

    expect(cardFields(card)).toEqual(["BG: 112 mg/dL /", `Updated: ${timeAgo(mills)}`]);
  });

  it.each([
    [Direction.NONE, "BG: 112 mg/dL"],
    [undefined, "BG: 112 mg/dL"],
    [Direction.NotComputable, "BG: 112 mg/dL ?"],
  ])("shows the trend %s as %s", async (direction, text) => {
    const current: V4GlucoseReading = { sgv: 112, mills: Date.now(), direction };

    expect(cardFields(await posted(command, async () => read(current)))).toContain(text);
  });

  describe("units", () => {
    const current: V4GlucoseReading = {
      sgv: 54,
      mills: Date.now(),
      direction: Direction.SingleDown,
    };
    const getLatest = async () => read(current);

    it("answers in the units of the member who asks", async () => {
      const getLinkDisplay = vi.fn().mockResolvedValue({ glucoseUnits: "Mmol" });

      expect(cardFields(await posted(command, getLatest, getLinkDisplay))).toContain(
        "BG: 3.0 mmol/L v"
      );
      expect(getLinkDisplay).toHaveBeenCalledExactlyOnceWith(
        "link-1",
        "discord",
        "chat-user-1",
        false
      );
    });

    it("answers in mg/dL when their units cannot be read", async () => {
      const failing = () => Promise.reject(new Error("API restarting"));

      expect(cardFields(await posted(command, getLatest, failing))).toContain("BG: 54 mg/dL v");
    });
  });

  it("says HIGH for a current reading past the sensor's range", async () => {
    const current: V4GlucoseReading = {
      sgv: 401,
      mills: Date.now(),
      direction: Direction.Flat,
      outsideSensorRange: SensorRangeSide.Above,
    };

    expect(cardFields(await posted(command, async () => read(current)))).toContain("BG: HIGH");
  });

  it("says that there is no current value when the site gives no reading", async () => {
    expect(await posted(command, async () => read(null))).toBe(
      "There is no current glucose value for Home."
    );
  });

  it("says that the read failed when it did", async () => {
    expect(await posted(command, () => Promise.reject(new Error("503")))).toBe(
      "Failed to fetch glucose data. Please try again."
    );
  });
});
