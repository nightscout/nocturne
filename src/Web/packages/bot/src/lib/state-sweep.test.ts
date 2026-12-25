import { afterEach, describe, expect, it, vi } from "vitest";
import { sweepExpiredState } from "./state-sweep.js";
import { withUpkeepConnection } from "./upkeep-connection.js";

interface Row {
  table: string;
  key: string;
  expiresAt: number | null;
}

const NOW = Date.parse("2026-11-29T00:00:00Z");
const MINUTE = 60_000;

let rows: Row[] = [];
const statements: string[] = [];

const EXPIRY_DELETE = /^DELETE FROM (\w+) WHERE expires_at IS NOT NULL AND expires_at <= now\(\)$/;

/**
 * Applies the expiry delete to the rows; any other statement fails the test, so a delete of
 * anything else cannot go unseen.
 */
const strictQuery = async (sql: string) => {
  statements.push(sql);
  const due = EXPIRY_DELETE.exec(sql);
  if (due) {
    rows = rows.filter(
      (row) => row.table !== due[1] || row.expiresAt === null || row.expiresAt > NOW
    );
    return { rows: [] };
  }
  throw new Error(`Unexpected statement: ${sql}`);
};
const query = vi.fn(strictQuery);

vi.mock("./upkeep-connection.js", () => ({
  withUpkeepConnection: vi.fn((_url: string, run: (client: unknown) => Promise<unknown>) =>
    run({ query })
  ),
}));

const keysIn = (table: string) => rows.filter((row) => row.table === table).map((row) => row.key);

describe("sweepExpiredState", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    query.mockReset();
    query.mockImplementation(strictQuery);
    rows = [];
    statements.length = 0;
  });

  it("runs on an upkeep connection to the bot's state database", async () => {
    await sweepExpiredState("postgres://nobody@localhost/state");

    expect(withUpkeepConnection).toHaveBeenCalledExactlyOnceWith(
      "postgres://nobody@localhost/state",
      expect.any(Function)
    );
  });

  it("deletes an expired Telegram media group the process stopped before it flushed, with the message text it held", async () => {
    rows = [
      {
        table: "chat_state_cache",
        key: "telegram:incoming-media-group:-100123:77",
        expiresAt: NOW - 5 * MINUTE,
      },
      {
        table: "chat_state_cache",
        key: "telegram:incoming-media-group:-100123:78",
        expiresAt: NOW + 20_000,
      },
    ];

    await sweepExpiredState("postgres://nobody@localhost/state");

    expect(keysIn("chat_state_cache")).toEqual(["telegram:incoming-media-group:-100123:78"]);
  });

  it.each(["chat_state_cache", "chat_state_lists", "chat_state_locks", "chat_state_queues"])(
    "deletes only the expired rows of %s, never one with no expiry or one not yet due",
    async (table) => {
      rows = [
        { table, key: "expired", expiresAt: NOW - MINUTE },
        { table, key: "due now", expiresAt: NOW },
        { table, key: "not yet due", expiresAt: NOW + MINUTE },
        { table, key: "no expiry", expiresAt: null },
      ];

      await sweepExpiredState("postgres://nobody@localhost/state");

      expect(keysIn(table)).toEqual(["not yet due", "no expiry"]);
    }
  );

  it("sends nothing but one expiry delete for each table that has an expiry column", async () => {
    await sweepExpiredState("postgres://nobody@localhost/state");

    expect(statements.map((sql) => EXPIRY_DELETE.exec(sql)?.[1]).sort()).toEqual([
      "chat_state_cache",
      "chat_state_lists",
      "chat_state_locks",
      "chat_state_queues",
    ]);
  });

  it("fails when a delete fails", async () => {
    query.mockRejectedValue(new Error("connection reset"));

    await expect(sweepExpiredState("postgres://nobody@localhost/state")).rejects.toThrow(
      "connection reset"
    );
  });
});
