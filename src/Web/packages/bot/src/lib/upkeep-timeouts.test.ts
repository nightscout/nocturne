import { afterEach, describe, expect, it, vi } from "vitest";
import {
  startFakePostgres,
  type FakePostgres,
  type FakePostgresMode,
} from "./fake-postgres.test-utils.js";
import { sweepExpiredState } from "./state-sweep.js";
import { purgeThreadHistory } from "./thread-history.js";

vi.mock("./upkeep-connection.js", async (importOriginal) => {
  const actual = await importOriginal<typeof import("./upkeep-connection.js")>();
  return {
    ...actual,
    withUpkeepConnection: <T>(
      url: string,
      run: Parameters<typeof actual.withUpkeepConnection<T>>[1]
    ) => actual.withUpkeepConnection(url, run, { connectMs: 150, statementMs: 150 }),
  };
});

let server: FakePostgres | undefined;

afterEach(async () => {
  await server?.stop();
  server = undefined;
});

const upkeeps = [
  ["sweepExpiredState", sweepExpiredState],
  ["purgeThreadHistory", purgeThreadHistory],
] as const;

describe.each(upkeeps)("%s against a server that stops answering", (_name, upkeep) => {
  it.each<FakePostgresMode>(["silent", "mute"])(
    "fails by itself when the server is %s, and leaves no connection open",
    async (mode) => {
      server = await startFakePostgres(mode);

      await expect(upkeep(server.url)).rejects.toThrow(/timeout/i);

      await vi.waitFor(() => expect(server!.open()).toBe(0));
    }
  );
});
