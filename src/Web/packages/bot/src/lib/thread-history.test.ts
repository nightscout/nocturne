import { afterEach, describe, expect, it, vi } from "vitest";
import { purgeThreadHistory } from "./thread-history.js";
import { withUpkeepConnection } from "./upkeep-connection.js";

const query = vi.fn();

vi.mock("./upkeep-connection.js", () => ({
  withUpkeepConnection: vi.fn((_url: string, run: (client: unknown) => Promise<unknown>) =>
    run({ query })
  ),
}));

describe("purgeThreadHistory", () => {
  afterEach(() => {
    vi.clearAllMocks();
    query.mockReset();
  });

  it("runs on an upkeep connection to the bot's state database", async () => {
    query.mockResolvedValue({ rows: [] });

    await purgeThreadHistory("postgres://nobody@localhost/state");

    expect(withUpkeepConnection).toHaveBeenCalledExactlyOnceWith(
      "postgres://nobody@localhost/state",
      expect.any(Function)
    );
  });

  it("deletes every thread history list from the bot's state and nothing else", async () => {
    query.mockResolvedValue({ rows: [] });

    await purgeThreadHistory("postgres://nobody@localhost/state");

    expect(query.mock.calls).toEqual([
      ["DELETE FROM chat_state_lists WHERE list_key LIKE $1", ["msg-history:%"]],
    ]);
  });

  it("fails when the delete fails", async () => {
    query.mockRejectedValue(new Error("connection reset"));

    await expect(purgeThreadHistory("postgres://nobody@localhost/state")).rejects.toThrow(
      "connection reset"
    );
  });
});
