import { afterEach, describe, expect, it, vi } from "vitest";
import { startFakePostgres, type FakePostgres } from "./fake-postgres.test-utils.js";
import { UPKEEP_TIMEOUTS, withUpkeepConnection } from "./upkeep-connection.js";

const logger = vi.hoisted(() => ({ warn: vi.fn(), error: vi.fn() }));
vi.mock("./logger.js", () => ({ createLogger: () => logger }));

// The app's BOT_STATE_SWEEP_INTERVAL_MS, which this package cannot import.
const SWEEP_INTERVAL_MS = 10 * 60_000;

const SHORT = { connectMs: 150, statementMs: 150 };

let server: FakePostgres | undefined;

afterEach(async () => {
  await server?.stop();
  server = undefined;
});

describe("UPKEEP_TIMEOUTS", () => {
  it.each(["connectMs", "statementMs"] as const)(
    "holds a %s that is on and under the sweep interval",
    (limit) => {
      expect(UPKEEP_TIMEOUTS[limit]).toBeGreaterThan(0);
      expect(UPKEEP_TIMEOUTS[limit]).toBeLessThan(SWEEP_INTERVAL_MS);
    }
  );
});

describe("withUpkeepConnection", () => {
  it("fails within the connect limit when the server never answers the login, and leaves no connection open", async () => {
    server = await startFakePostgres("silent");
    const run = vi.fn();

    await expect(withUpkeepConnection(server.url, run, SHORT)).rejects.toThrow(/timeout/i);

    expect(run).not.toHaveBeenCalled();
    expect(server.accepted()).toBe(1);
    await vi.waitFor(() => expect(server!.open()).toBe(0));
  });

  it("fails within the statement limit when the server never answers a query, and leaves no connection open", async () => {
    server = await startFakePostgres("mute");
    const run = vi.fn();

    await expect(withUpkeepConnection(server.url, run, SHORT)).rejects.toThrow(/timeout/i);

    expect(run).not.toHaveBeenCalled();
    await vi.waitFor(() => expect(server!.open()).toBe(0));
  });

  it("fails within the statement limit when the work itself sends a query nobody answers", async () => {
    server = await startFakePostgres("answering");

    await expect(
      withUpkeepConnection(
        server.url,
        async (client) => {
          await client.query("SELECT 1");
          server!.setMode("mute");
          await client.query("SELECT 2");
        },
        SHORT
      )
    ).rejects.toThrow(/timeout/i);

    expect(server.queries).toContain("SELECT 1");
    expect(server.queries).toContain("SELECT 2");
    await vi.waitFor(() => expect(server!.open()).toBe(0));
  });

  it("logs, and does not throw in the process, when the server drops the connection while it is idle", async () => {
    server = await startFakePostgres("answering");

    await withUpkeepConnection(server.url, async (client) => {
      await client.query("SELECT 1");
      server!.drop();
      await vi.waitFor(() => expect(logger.warn).toHaveBeenCalledOnce());
    });
  });

  it("returns what the work returns and closes the connection", async () => {
    server = await startFakePostgres("answering");

    const result = await withUpkeepConnection(server.url, async (client) => {
      await client.query("SELECT 1");
      return "done";
    });

    expect(result).toBe("done");
    await vi.waitFor(() => expect(server!.open()).toBe(0));
  });

  it("closes the connection and fails with the work's error when the work fails", async () => {
    server = await startFakePostgres("answering");

    await expect(
      withUpkeepConnection(server.url, async () => {
        throw new Error("the delete failed");
      })
    ).rejects.toThrow("the delete failed");

    await vi.waitFor(() => expect(server!.open()).toBe(0));
  });

  it("holds one connection however many queries the work sends at once", async () => {
    server = await startFakePostgres("answering");

    await withUpkeepConnection(server.url, async (client) => {
      await Promise.all([
        client.query("SELECT 1"),
        client.query("SELECT 2"),
        client.query("SELECT 3"),
      ]);
    });

    expect(server.accepted()).toBe(1);
  });

  it("creates the state tables before the work runs", async () => {
    server = await startFakePostgres("answering");

    await withUpkeepConnection(server.url, async () => {
      expect(
        server!.queries.some((sql) => /CREATE TABLE IF NOT EXISTS chat_state_cache/i.test(sql))
      ).toBe(true);
    });
  });
});
