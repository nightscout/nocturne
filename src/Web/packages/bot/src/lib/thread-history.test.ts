import { afterEach, describe, expect, it, vi } from "vitest";
import { PostgresStateAdapter } from "@chat-adapter/state-pg";
import { createBotState } from "./bot-state.js";
import { purgeThreadHistory } from "./thread-history.js";

const query = vi.fn();

const logger = { info: vi.fn(), warn: vi.fn(), error: vi.fn(), debug: vi.fn(), child: vi.fn() };

vi.mock("./bot-state.js", () => ({
  createBotState: vi.fn(() => new PostgresStateAdapter({ client: { query } as never, logger })),
}));

describe("purgeThreadHistory", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    query.mockReset();
  });

  it("opens the bot's state with the factory the bot uses", async () => {
    query.mockResolvedValue({ rows: [] });

    await purgeThreadHistory("postgres://nobody@localhost/state");

    expect(createBotState).toHaveBeenCalledWith("postgres://nobody@localhost/state");
  });

  it("deletes every thread history list from the bot's state and lets go of the connection", async () => {
    query.mockResolvedValue({ rows: [] });
    const disconnect = vi.spyOn(PostgresStateAdapter.prototype, "disconnect");

    await purgeThreadHistory("postgres://nobody@localhost/state");

    const deletes = query.mock.calls.filter(([sql]) => String(sql).startsWith("DELETE"));
    expect(deletes).toEqual([["DELETE FROM chat_state_lists WHERE list_key LIKE $1", ["msg-history:%"]]]);
    expect(disconnect).toHaveBeenCalledOnce();
  });

  it("lets go of the connection when the delete fails", async () => {
    query.mockImplementation(async (sql: string) => {
      if (sql.startsWith("DELETE")) throw new Error("connection reset");
      return { rows: [] };
    });
    const disconnect = vi.spyOn(PostgresStateAdapter.prototype, "disconnect");

    await expect(purgeThreadHistory("postgres://nobody@localhost/state")).rejects.toThrow("connection reset");
    expect(disconnect).toHaveBeenCalledOnce();
  });
});
