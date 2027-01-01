import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { ApiException } from "@nocturne/api-client";
import type { Entry } from "#lib/websocket/types.js";
import { GlucoseList, NoteList, RecordList, newestFirst } from "./window-list.svelte";
import { readServerClock } from "./server-clock.svelte";

const NOW = Date.parse("2026-10-20T12:00:00Z");
const MINUTE = 60_000;
const HOUR = 60 * MINUTE;

interface Row {
  id?: string;
  mills?: number;
  insulin?: number;
}

const row = (id: string, mills: number, insulin?: number): Row => ({ id, mills, insulin });
const ids = (list: { rows: Row[] }) => list.rows.map((held) => held.id);
const offline = () => new Error("offline");
const refusal = (status: number) => new ApiException("Refused", status, "", {}, null);

beforeEach(() => {
  vi.useFakeTimers();
  vi.setSystemTime(NOW);
  vi.spyOn(console, "error").mockImplementation(() => {});
});

afterEach(() => {
  // The clocks agree again, for the next test.
  readServerClock(Date.now(), Date.now());
  vi.useRealTimers();
  vi.restoreAllMocks();
});

describe("NoteList", () => {
  it("keeps the writer a read named when a live edit arrives without one", async () => {
    const note = { id: "n", mills: Date.now(), text: "stressed", author: "Anna" };
    const list = new NoteList({ name: "notes", cap: 10, read: () => Promise.resolve([note]) });
    (await list.read())();

    list.apply("update", { doc: { ...note, text: "calm", author: undefined } });
    expect(list.rows).toMatchObject([{ text: "calm", author: "Anna" }]);

    list.apply("delete", { doc: undefined, id: "n" });
    expect(list.rows).toEqual([]);
  });
});

describe("RecordList", () => {
  function makeList(cap = 5) {
    const read = vi.fn<(from: string, to: string, limit: number) => Promise<Row[] | "refused">>();
    read.mockResolvedValue([]);
    const list = new RecordList<Row>({ name: "boluses", cap, read });
    /** Reads at `atMs` with `answer` and lands it; returns how many rows were new. */
    const readAt = async (
      atMs: number,
      answer: Row[] | "refused" | Error = []
    ): Promise<number> => {
      vi.setSystemTime(atMs);
      if (answer instanceof Error) read.mockRejectedValueOnce(answer);
      else read.mockResolvedValueOnce(answer);
      return (await list.read())();
    };
    /** Asks for a read now; the result answers it with rows and lands it. */
    const ask = () => {
      let answer!: (rows: Row[]) => void;
      read.mockReturnValueOnce(new Promise((resolve) => (answer = resolve)));
      const pending = list.read();
      return async (rows: Row[]): Promise<number> => {
        answer(rows);
        return (await pending)();
      };
    };
    const lastFrom = () => Date.parse(read.mock.calls.at(-1)![0]);
    return { list, read, readAt, ask, lastFrom };
  }

  describe("told to start over", () => {
    /** A list whose reads cover the last half hour, and that holds a row from two days ago. */
    async function holdingOlder() {
      const made = makeList();
      await made.readAt(NOW - 25 * HOUR, [row("older", NOW - 48 * HOUR)]);
      await made.readAt(NOW, [row("a", NOW), row("older", NOW - 48 * HOUR)]);
      expect(ids(made.list)).toEqual(["a", "older"]);
      return made;
    }

    it("keeps the rows until a read answers, then only what the last day's read brings", async () => {
      const { list, readAt, lastFrom } = await holdingOlder();

      list.startOver();
      expect(ids(list)).toEqual(["a", "older"]);
      const missed = await readAt(NOW + MINUTE, [row("b", NOW - HOUR)]);

      expect(lastFrom()).toBe(NOW + MINUTE - 24 * HOUR);
      expect(ids(list)).toEqual(["b"]);
      expect(missed).toBe(0);
    });

    it("does so once", async () => {
      const { list, readAt, lastFrom } = await holdingOlder();
      list.startOver();
      await readAt(NOW + MINUTE, [row("a", NOW)]);

      const missed = await readAt(NOW + 2 * MINUTE, [row("a", NOW), row("b", NOW + MINUTE)]);

      expect(lastFrom()).toBe(NOW - 2 * MINUTE);
      expect(missed).toBe(1);
    });

    it("still owes it after a read that failed, and keeps the rows", async () => {
      const { list, readAt } = await holdingOlder();
      list.startOver();

      await readAt(NOW + MINUTE, offline());
      expect(ids(list)).toEqual(["a", "older"]);
      expect(list.failed).toBe(true);
      await readAt(NOW + 2 * MINUTE, []);

      expect(ids(list)).toEqual([]);
      expect(list.failed).toBe(false);
    });

    it("still owes it after a read asked for before", async () => {
      const { list, readAt, ask } = await holdingOlder();
      const early = ask();
      list.startOver();

      await early([row("a", NOW)]);
      expect(ids(list)).toEqual(["a", "older"]);
      await readAt(NOW + MINUTE, []);

      expect(ids(list)).toEqual([]);
    });

    it("keeps a row that arrives while the read is in flight", async () => {
      const { list, ask } = await holdingOlder();
      list.startOver();
      const answer = ask();
      list.apply("create", { doc: row("live", NOW) });

      await answer([]);

      expect(ids(list)).toEqual(["live"]);
    });
  });

  describe("what a read asks for", () => {
    it("is the last day at first, up to the cap", async () => {
      const { read, readAt } = makeList(5);

      await readAt(NOW);

      expect(read).toHaveBeenCalledExactlyOnceWith(
        "2026-10-19T12:00:00.000Z",
        "2026-10-20T12:05:00.000Z",
        5
      );
    });

    it("ends by the server's clock, on a device whose clock is behind or ahead", async () => {
      const { read, readAt } = makeList(5);
      const lastTo = () => read.mock.calls.at(-1)![1];

      readServerClock(NOW + 10 * MINUTE, NOW);
      await readAt(NOW);
      expect(lastTo()).toBe("2026-10-20T12:15:00.000Z");

      vi.setSystemTime(NOW + HOUR);
      readServerClock(NOW, NOW + HOUR);
      await readAt(NOW + HOUR);
      expect(lastTo()).toBe("2026-10-20T12:05:00.000Z");
    });

    it("starts a margin before the period the last read covered", async () => {
      const { list, readAt, lastFrom } = makeList();
      await readAt(NOW, [row("a", NOW)]);
      list.add([row("live", NOW + 5 * MINUTE)]);

      await readAt(NOW + 10 * MINUTE);

      expect(lastFrom()).toBe(NOW - 2 * MINUTE);
    });

    it("starts from the newest row when that is older, for rows an uploader stores late", async () => {
      const { readAt, lastFrom } = makeList();
      await readAt(NOW, [row("a", NOW - 40 * MINUTE)]);

      await readAt(NOW + MINUTE);

      expect(lastFrom()).toBe(NOW - 42 * MINUTE);
    });

    it("never starts more than a day back", async () => {
      const { readAt, lastFrom } = makeList();
      await readAt(NOW, [row("a", NOW - 23 * HOUR)]);

      await readAt(NOW + 2 * HOUR);

      expect(lastFrom()).toBe(NOW - 22 * HOUR);
    });

    it("counts the period from when the last read was asked for, not from when it landed", async () => {
      const { list, read, readAt, lastFrom } = makeList();
      let answer!: (rows: Row[]) => void;
      read.mockReturnValueOnce(new Promise((resolve) => (answer = resolve)));
      const pending = list.read();
      vi.setSystemTime(NOW + 10 * MINUTE);
      answer([row("a", NOW + 9 * MINUTE)]);
      (await pending)();

      await readAt(NOW + 11 * MINUTE);

      expect(lastFrom()).toBe(NOW - 2 * MINUTE);
    });
  });

  describe("a whole read", () => {
    it("starts where the reads began to cover, and leaves the next read short", async () => {
      const { list, read, readAt, lastFrom } = makeList();
      await readAt(NOW, [row("a", NOW)]);
      vi.setSystemTime(NOW + HOUR);
      read.mockResolvedValueOnce([row("b", NOW + HOUR)]);

      (await list.read(NOW + HOUR, true))();
      expect(lastFrom()).toBe(NOW - 23 * HOUR);
      await readAt(NOW + 2 * HOUR);

      expect(lastFrom()).toBe(NOW + HOUR - 2 * MINUTE);
    });

    it("stays owed to the next read when it fails", async () => {
      const { list, read, readAt, lastFrom } = makeList();
      await readAt(NOW, [row("a", NOW)]);
      read.mockRejectedValueOnce(offline());
      (await list.read(NOW + HOUR, true))();

      await readAt(NOW + 2 * HOUR);

      expect(lastFrom()).toBe(NOW - 22 * HOUR);
    });
  });

  describe("the period an answer covers", () => {
    it("takes the edit no event brought", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW, [row("a", NOW, 1)]);

      expect(await readAt(NOW + MINUTE, [row("a", NOW, 2)])).toBe(0);

      expect(list.rows).toEqual([row("a", NOW, 2)]);
    });

    it("loses the row whose delete no event brought", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW, [row("b", NOW), row("a", NOW - MINUTE)]);

      await readAt(NOW + MINUTE, [row("b", NOW)]);

      expect(ids(list)).toEqual(["b"]);
    });

    it("moves a row an edit took out of it or brought into it", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW, [row("b", NOW), row("a", NOW - 3 * HOUR)]);

      await readAt(NOW + MINUTE, [row("a", NOW - MINUTE)]);

      expect(list.rows).toEqual([row("a", NOW - MINUTE)]);
    });

    it("says nothing about a row stamped after the time the read asked up to", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW, [row("a", NOW)]);
      list.add([row("ahead", NOW + 8 * MINUTE)]);

      await readAt(NOW + MINUTE, [row("a", NOW)]);

      expect(ids(list)).toEqual(["ahead", "a"]);
    });

    it("says nothing about the rows before it", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW, [row("b", NOW), row("a", NOW - HOUR)]);

      await readAt(NOW + MINUTE, [row("b", NOW)]);

      expect(ids(list)).toEqual(["b", "a"]);
    });

    it("leaves the held array in place when nothing changed", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW, [row("b", NOW), row("a", NOW - MINUTE)]);
      const held = list.rows;

      await readAt(NOW + MINUTE, [row("b", NOW), row("a", NOW - MINUTE)]);

      expect(list.rows).toBe(held);
    });

    it("keeps every row when the read fails or is refused", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW, [row("a", NOW)]);

      await readAt(NOW + MINUTE, offline());
      await readAt(NOW + 2 * MINUTE, refusal(403));

      expect(ids(list)).toEqual(["a"]);
    });
  });

  describe("a held row missing from a short answer", () => {
    async function lostRow() {
      const made = makeList();
      await made.readAt(NOW, [row("a", NOW)]);
      await made.readAt(NOW + MINUTE, []);
      return made;
    }

    it("makes the next read whole, which finds the row where it moved to", async () => {
      const { list, readAt, lastFrom } = await lostRow();
      expect(lastFrom()).toBe(NOW - 2 * MINUTE);
      expect(list.wholeDue).toBe(true);

      await readAt(NOW + MINUTE, [row("a", NOW - HOUR)]);

      expect(lastFrom()).toBe(NOW + MINUTE - 24 * HOUR);
      expect(list.rows).toEqual([row("a", NOW - HOUR)]);
    });

    it("asks for no second whole read, whatever the first one lacks", async () => {
      const { list, read, readAt, lastFrom } = await lostRow();
      list.add([row("b", NOW)]);

      await readAt(NOW + 2 * MINUTE, []);
      expect(ids(list)).toEqual([]);
      expect(list.wholeDue).toBe(false);
      read.mockResolvedValueOnce([]);
      (await list.read(NOW + 3 * MINUTE))();

      expect(lastFrom()).toBe(NOW - 2 * MINUTE);
    });

    it("still owes the whole read after it fails, and does not ask for it at once", async () => {
      const { list, readAt, lastFrom } = await lostRow();

      await readAt(NOW + 2 * MINUTE, offline());
      expect(list.wholeDue).toBe(false);
      await readAt(NOW + 3 * MINUTE);

      expect(lastFrom()).toBe(NOW + 3 * MINUTE - 24 * HOUR);
    });

    it("is not one that arrived live during the read", async () => {
      const { list, readAt, ask } = makeList();
      await readAt(NOW, [row("a", NOW)]);
      vi.setSystemTime(NOW + MINUTE);
      const answer = ask();

      list.apply("create", { doc: row("live", NOW + MINUTE) });
      await answer([row("a", NOW)]);

      expect(ids(list)).toEqual(["live", "a"]);
      expect(list.wholeDue).toBe(false);
    });
  });

  it("marks the list for an answer it cannot merge, and stops recording live events", async () => {
    const { list, readAt } = makeList();
    await readAt(NOW, [row("a", NOW)]);
    const recorded = () => (list as unknown as { arrived: unknown[] }).arrived;

    expect(await readAt(NOW + MINUTE, [null as unknown as Row])).toBe(0);
    list.apply("create", { doc: row("live", NOW + MINUTE) });

    expect(list.failed).toBe(true);
    expect(recorded()).toEqual([]);
    expect(ids(list)).toEqual(["live", "a"]);
  });

  describe("a live event during a read", () => {
    it("keeps a delete, which the answer was taken before", async () => {
      const { list, readAt, ask } = makeList();
      await readAt(NOW, [row("a", NOW)]);
      const answer = ask();

      list.apply("delete", { doc: {}, id: "a" });
      await answer([row("a", NOW)]);

      expect(list.rows).toEqual([]);
    });

    it("keeps an edit over the version the answer holds", async () => {
      const { list, readAt, ask } = makeList();
      await readAt(NOW, [row("a", NOW, 1)]);
      const answer = ask();

      list.apply("update", { doc: row("a", NOW, 2) });
      await answer([row("a", NOW, 1)]);

      expect(list.rows).toEqual([row("a", NOW, 2)]);
    });

    it("keeps a new row the answer lacks, and does not count it as missed", async () => {
      const { list, readAt, ask } = makeList();
      await readAt(NOW, [row("a", NOW - MINUTE)]);
      const answer = ask();

      list.apply("create", { doc: row("live", NOW) });

      expect(await answer([row("a", NOW - MINUTE)])).toBe(0);
      expect(ids(list)).toEqual(["live", "a"]);
    });

    it("counts for the later of two reads only when it came after that one was asked for", async () => {
      const { list, readAt, ask } = makeList();
      await readAt(NOW, [row("b", NOW), row("a", NOW)]);
      const early = ask();
      list.apply("delete", { doc: {}, id: "a" });
      const late = ask();
      list.apply("delete", { doc: {}, id: "b" });

      await late([row("b", NOW), row("a", NOW)]);
      expect(ids(list)).toEqual(["a"]);
      await early([row("b", NOW)]);

      expect(ids(list)).toEqual(["a"]);
    });
  });

  it("counts the missed rows a read brings, and not a first answer", async () => {
    const { readAt } = makeList();

    expect(await readAt(NOW, offline())).toBe(0);
    expect(await readAt(NOW + MINUTE, [row("a", NOW)])).toBe(0);
    expect(await readAt(NOW + HOUR, [row("a", NOW), row("b", NOW + MINUTE)])).toBe(1);
  });

  describe("a clock set back", () => {
    it("does not hide a failure behind the answer stamped ahead of it", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW + HOUR);

      await readAt(NOW, offline());

      expect(list.failed).toBe(true);
    });

    it("does not keep the mark through an answer stamped before the failure", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW + HOUR, offline());

      await readAt(NOW);

      expect(list.failed).toBe(false);
    });

    it("reads the whole day when the period's end lies ahead of now", async () => {
      const { readAt, lastFrom } = makeList();
      await readAt(NOW + HOUR, [row("ahead", NOW + HOUR)]);

      await readAt(NOW);

      expect(lastFrom()).toBe(NOW - 24 * HOUR);
    });

    it("reads the whole day after a jump of more than a day dropped the rows", async () => {
      const { list, readAt, lastFrom } = makeList();
      const rows = [row("b", NOW), row("a", NOW - HOUR)];
      await readAt(NOW, rows);
      await readAt(NOW + 30 * HOUR);

      await readAt(NOW + 5 * MINUTE, rows);

      expect(lastFrom()).toBe(NOW + 5 * MINUTE - 24 * HOUR);
      expect(ids(list)).toEqual(["b", "a"]);
    });
  });

  describe("a read that fails", () => {
    it("leaves its own start to the next read when a live row newer than it lands", async () => {
      const { list, readAt, lastFrom } = makeList();
      await readAt(NOW, [row("a", NOW - HOUR)]);
      await readAt(NOW + 30 * MINUTE, offline());
      list.apply("create", { doc: row("live", NOW + 35 * MINUTE) });

      await readAt(NOW + 40 * MINUTE);

      expect(lastFrom()).toBe(NOW - 62 * MINUTE);
      expect(list.failed).toBe(false);
    });

    it("keeps the rows, marks the list and leaves the next read the whole gap", async () => {
      const { list, readAt, lastFrom } = makeList();
      await readAt(NOW, [row("a", NOW)]);

      expect(await readAt(NOW + 2 * HOUR, offline())).toBe(0);
      expect(ids(list)).toEqual(["a"]);
      expect(list.failed).toBe(true);
      list.apply("create", { doc: row("live", Date.now()) });
      await readAt(NOW + 3 * HOUR, [
        row("live", NOW + 2 * HOUR),
        row("missed", NOW + HOUR),
        row("a", NOW),
      ]);

      expect(lastFrom()).toBe(NOW - 2 * MINUTE);
      expect(ids(list)).toEqual(["live", "missed", "a"]);
      expect(list.failed).toBe(false);
    });

    it("stays marked through live rows, which show at once", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW, offline());

      list.apply("create", { doc: row("live", NOW) });
      list.add([row("pushed", NOW - MINUTE)]);

      expect(ids(list)).toEqual(["live", "pushed"]);
      expect(list.failed).toBe(true);
    });

    it("does not undo a later read that answered first", async () => {
      const { list, read, readAt } = makeList();
      let fail!: (error: Error) => void;
      read.mockReturnValueOnce(new Promise((_, reject) => (fail = reject)));
      const early = list.read();
      await readAt(NOW + MINUTE);
      fail(offline());
      (await early)();

      expect(list.failed).toBe(false);
    });

    it("is not cleared by an earlier read that answers after it", async () => {
      const { list, read, readAt } = makeList();
      let answer!: (rows: Row[]) => void;
      read.mockReturnValueOnce(new Promise((resolve) => (answer = resolve)));
      const early = list.read();
      await readAt(NOW + MINUTE, offline());
      answer([]);
      (await early)();

      expect(list.failed).toBe(true);
    });
  });

  describe("the period of a gap", () => {
    it("runs from the newest row a read brought to when the latest missed read was asked for", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW, [row("a", NOW - HOUR)]);
      expect(list.gap).toBeNull();

      await readAt(NOW + 30 * MINUTE, offline());
      list.feedArrived();
      expect(list.gap).toEqual({ fromMs: NOW - HOUR, toMs: NOW + 30 * MINUTE });
      await readAt(NOW + HOUR, offline());
      list.feedArrived();
      expect(list.gap).toEqual({ fromMs: NOW - HOUR, toMs: NOW + HOUR });

      await readAt(NOW + 2 * HOUR);
      expect(list.gap).toBeNull();
    });

    it("does not reach over the live rows that came after it", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW, [row("a", NOW)]);
      await readAt(NOW + 30 * MINUTE, offline());

      list.apply("create", { doc: row("live", NOW + 40 * MINUTE) });
      list.feedArrived();

      expect(list.gap).toEqual({ fromMs: NOW, toMs: NOW + 30 * MINUTE });
    });

    it("does not open on a list whose reads all answered, when the feed goes silent", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW, [row("a", NOW)]);

      list.feedSilent();
      list.loseFeed();

      expect(list.failed).toBe(false);
    });

    it("has no known start before any read answers", async () => {
      const { list, readAt } = makeList();

      await readAt(NOW, offline());

      expect(list.gap).toEqual({ fromMs: 0, toMs: Infinity });
    });

    it("has no end until a live event arrives, and again once the feed is silent", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW, [row("a", NOW)]);

      await readAt(NOW + HOUR, offline());
      expect(list.gap?.toMs).toBe(Infinity);
      list.feedArrived();
      expect(list.gap?.toMs).toBe(NOW + HOUR);
      list.feedSilent();
      expect(list.gap?.toMs).toBe(Infinity);
      list.feedArrived();

      expect(list.gap?.toMs).toBe(NOW + HOUR);
    });

    it("has no end for a refused list, whatever arrives", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW, [row("a", NOW)]);
      await readAt(NOW + HOUR, refusal(403));

      list.feedArrived();

      expect(list.gap).toEqual({ fromMs: NOW, toMs: Infinity });
    });

    it.each(["before", "after"])(
      "has no end when the feed was lost %s the missed read, until a read answers",
      async (lost) => {
        const { list, readAt } = makeList();
        await readAt(NOW, [row("a", NOW)]);

        if (lost === "before") list.loseFeed();
        await readAt(NOW + HOUR, offline());
        list.feedArrived();
        if (lost === "after") list.loseFeed();
        list.feedArrived();
        expect(list.gap?.toMs).toBe(Infinity);
        await readAt(NOW + 2 * HOUR, offline());
        list.feedArrived();
        expect(list.gap?.toMs).toBe(Infinity);
        await readAt(NOW + 3 * HOUR);
        expect(list.gap).toBeNull();
        await readAt(NOW + 4 * HOUR, offline());
        list.feedArrived();

        expect(list.gap?.toMs).toBe(NOW + 4 * HOUR);
      }
    );

    it("keeps no end when the read that answers was asked for before the feed was lost", async () => {
      const { list, readAt, ask } = makeList();
      await readAt(NOW, [row("a", NOW)]);
      const early = ask();
      list.loseFeed();
      await readAt(NOW + HOUR, offline());

      await early([row("a", NOW)]);
      list.feedArrived();

      expect(list.gap?.toMs).toBe(Infinity);
    });

    it("shrinks to what an earlier read that answers after it leaves", async () => {
      const { list, readAt, ask } = makeList();
      await readAt(NOW, [row("a", NOW)]);
      vi.setSystemTime(NOW + HOUR);
      const early = ask();
      await readAt(NOW + 2 * HOUR, offline());

      await early([row("b", NOW + HOUR), row("a", NOW)]);
      list.feedArrived();

      expect(list.gap).toEqual({ fromMs: NOW + HOUR, toMs: NOW + 2 * HOUR });
    });
  });

  it("takes an empty answer as one, which clears the mark", async () => {
    const { list, readAt } = makeList();
    await readAt(NOW, offline());

    await readAt(NOW + MINUTE, []);

    expect(list.failed).toBe(false);
    expect(list.rows).toEqual([]);
  });

  describe("a refused read", () => {
    it.each([401, 403])("is no failure for a list never read (%i)", async (status) => {
      const { list, readAt } = makeList();

      await readAt(NOW, refusal(status));

      expect(list.failed).toBe(false);
      expect(console.error).not.toHaveBeenCalled();
    });

    it("is what an answer that withholds the rows counts as", async () => {
      const { list, readAt } = makeList();

      await readAt(NOW, "refused");
      expect([list.failed, list.refused, list.rows]).toEqual([false, true, []]);

      await readAt(NOW + MINUTE, []);
      expect(list.refused).toBe(false);
    });

    it("marks a list that had answered, until a read answers again", async () => {
      const { list, readAt, lastFrom } = makeList();
      await readAt(NOW, [row("a", NOW)]);

      await readAt(NOW + HOUR, refusal(403));
      expect([list.failed, list.refused]).toEqual([true, true]);
      await readAt(NOW + 2 * HOUR);

      expect(lastFrom()).toBe(NOW - 2 * MINUTE);
      expect([list.failed, list.refused]).toEqual([false, false]);
    });

    it("covers no period, so a gap stays marked", async () => {
      const { list, readAt, lastFrom } = makeList();
      await readAt(NOW, [row("a", NOW)]);
      await readAt(NOW + HOUR, offline());

      await readAt(NOW + 2 * HOUR, refusal(401));
      expect(list.failed).toBe(true);
      await readAt(NOW + 3 * HOUR);

      expect(lastFrom()).toBe(NOW - 2 * MINUTE);
      expect(list.failed).toBe(false);
    });
  });

  describe("a full page", () => {
    const page = (oldestMs: number): Row[] =>
      [4, 3, 2, 1, 0].map((i) => row(`p${i}`, oldestMs + i * MINUTE));

    it("drops the held rows when it does not reach back to the covered period", async () => {
      const { list, read, readAt } = makeList(5);
      await readAt(NOW, [row("a", NOW - MINUTE)]);
      vi.setSystemTime(NOW + 2 * HOUR);
      // The page repeats a row, so the cap alone would leave room for the old one.
      const served = page(NOW + HOUR);
      list.add([served[0]]);
      read.mockResolvedValueOnce([served[0], ...served.slice(0, 4)]);

      const land = await list.read();
      land();

      expect(ids(list)).not.toContain("a");
      expect(list.failed).toBe(false);
    });

    it("keeps the held rows when it reaches the covered period", async () => {
      const { list, readAt } = makeList(6);
      await readAt(NOW, [row("edge", NOW), row("a", NOW - MINUTE)]);
      const served = page(NOW);
      list.add([served[0]]);

      await readAt(NOW + 10 * MINUTE, [served[0], served[0], ...served.slice(0, 3), served[4]]);

      expect(ids(list)).toContain("a");
    });
  });

  it("replaces rows only after the oldest one of a full page", async () => {
    const { list, readAt } = makeList(3);
    const at = (minutes: number) => NOW + minutes * MINUTE;
    await readAt(at(0), [row("gone", at(-1)), row("edge", at(-2))]);
    list.add([row("older", at(-3))]);

    await readAt(at(1), [row("c", at(1)), row("c", at(1)), row("b", at(-2))]);

    expect(ids(list)).toEqual(["c", "edge", "b"]);
  });

  describe("a gap older than a day", () => {
    it("stays marked, with the rows held, until a read answers", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW, [row("a", NOW)]);

      await readAt(NOW + 30 * HOUR, offline());

      expect(ids(list)).toEqual(["a"]);
      expect(list.failed).toBe(true);
    });

    it("is closed by starting again from the last day, without the rows before it", async () => {
      const { list, readAt, lastFrom } = makeList();
      await readAt(NOW, [row("a", NOW)]);

      await readAt(NOW + 30 * HOUR, [row("b", NOW + 29 * HOUR)]);

      expect(lastFrom()).toBe(NOW + 6 * HOUR);
      expect(ids(list)).toEqual(["b"]);
      expect(list.failed).toBe(false);
    });
  });

  describe("a live event", () => {
    it("replaces a held record by id, newest first and within the cap", () => {
      const { list } = makeList(2);
      list.add([row("a", NOW - 2), row("b", NOW - 3)]);

      expect(list.apply("update", { doc: row("b", NOW - 1) })).toBe(true);
      expect(ids(list)).toEqual(["b", "a"]);
      expect(list.apply("create", { doc: row("c", NOW) })).toBe(true);
      expect(ids(list)).toEqual(["c", "b"]);
    });

    it("removes the record a delete names, and reports no change when none is held", () => {
      const { list } = makeList();
      list.add([row("a", NOW)]);

      expect(list.apply("delete", { doc: {}, id: "other" })).toBe(false);
      expect(list.apply("delete", { doc: {}, id: "a" })).toBe(true);
      expect(list.rows).toEqual([]);
    });

    it("adds no record from over a day ago, and drops a held one moved there", () => {
      const { list } = makeList();
      list.add([row("a", NOW)]);

      expect(list.apply("create", { doc: row("old", NOW - 25 * HOUR) })).toBe(false);
      expect(list.apply("update", { doc: row("a", NOW - 25 * HOUR) })).toBe(true);
      expect(list.rows).toEqual([]);
    });
  });

  describe("two records of one time", () => {
    const [low, high] = [row("0198c2a4-0000", NOW, 1), row("0198c2a4-0001", NOW, 2)];
    const newestIdFirst = [high.id, low.id];

    it.each([
      ["the later record last", [low, high]],
      ["the later record first", [high, low]],
    ])("lead with the later record, live with %s", (_, arrival) => {
      const { list } = makeList();

      for (const doc of arrival) list.apply("create", { doc });
      expect(ids(list)).toEqual(newestIdFirst);

      list.apply("update", { doc: { ...low, insulin: 3 } });
      expect(ids(list)).toEqual(newestIdFirst);
    });

    it("keep that order after a reload", async () => {
      const { list, readAt } = makeList();
      await readAt(NOW, [high, low]);

      expect(ids(list)).toEqual(newestIdFirst);
    });
  });

  it("marks only a list no read has answered when the first load breaks off", async () => {
    const unread = makeList();
    const answered = makeList();
    await answered.readAt(NOW);

    unread.list.failUnread();
    answered.list.failUnread();

    expect([unread.list.failed, answered.list.failed]).toEqual([true, false]);
  });
});

describe("GlucoseList", () => {
  const reading = (id: string, mills: number, sgv = 120): Entry =>
    ({ _id: id, type: "sgv", sgv, mills }) as Entry;
  const names = (list: GlucoseList) => list.rows.map((entry) => entry._id);

  function makeList() {
    const read = vi.fn<(from: string, to: string, limit: number) => Promise<Entry[]>>();
    const first = vi.fn<(from: string) => Promise<Entry[]>>();
    read.mockResolvedValue([]);
    first.mockResolvedValue([]);
    const list = new GlucoseList({
      name: "glucose",
      cap: 5,
      read,
      firstRead: { from: (nowMs) => new Date(nowMs - 3 * HOUR).toISOString(), read: first },
    });
    const readAt = async (atMs: number) => (await list.read(atMs))();
    return { list, read, first, readAt };
  }

  it("drops a reading stamped ahead of the clock when it starts over, as a slow clock sees the newest", async () => {
    const { list, first, readAt } = makeList();
    first.mockResolvedValue([reading("left", NOW - MINUTE)]);
    await readAt(NOW);
    list.addCreated([reading("ahead", NOW + 2 * MINUTE, 300)]);
    list.startOver();

    await readAt(NOW + 1_000);

    expect(names(list)).toEqual(["left"]);
  });

  describe("two readings of one time", () => {
    // The uploader's ids sort the other way from the ids of the records.
    const older = { ...reading("f-uploaded", NOW, 100), recordId: "0198c2a4-0000" };
    const newer = { ...reading("a-uploaded", NOW, 140), recordId: "0198c2a4-0001" };
    const newestFirstNames = ["a-uploaded", "f-uploaded"];
    const orders: [string, Entry[]][] = [
      ["the newer last", [older, newer]],
      ["the newer first", [newer, older]],
    ];

    describe.each(orders)("that arrive with %s", (_, [first, second]) => {
      it("lead with the newer after add", () => {
        const { list } = makeList();
        list.add([first]);
        list.add([second]);
        expect(names(list)).toEqual(newestFirstNames);
      });

      it("lead with the newer after addCreated, in one batch or two", () => {
        const batch = makeList().list;
        batch.addCreated([first, second]);
        expect(names(batch)).toEqual(newestFirstNames);

        const { list } = makeList();
        list.addCreated([first]);
        list.addCreated([second]);
        expect(names(list)).toEqual(newestFirstNames);
      });

      it("lead with the newer when add brings a reading before its create", () => {
        const { list } = makeList();
        for (const entry of [first, second]) {
          list.add([entry]);
          list.addCreated([entry]);
        }
        expect(names(list)).toEqual(newestFirstNames);
      });

      it("lead with the newer after either is replaced", () => {
        const { list } = makeList();
        list.add([first, second]);
        list.replace({ ...first, sgv: 111 });
        list.replace({ ...second, sgv: 122 });
        expect(names(list)).toEqual(newestFirstNames);
      });

      it("lead with the newer after a backfill brings the second", async () => {
        const { list, first: firstRead, read, readAt } = makeList();
        firstRead.mockResolvedValueOnce([first]);
        await readAt(NOW);
        read.mockResolvedValueOnce([newer, older]);
        await readAt(NOW + MINUTE);
        expect(names(list)).toEqual(newestFirstNames);
      });

      it("lead with the newer when the second is live before a first read without it", async () => {
        const { list, first: firstRead } = makeList();
        firstRead.mockResolvedValueOnce([first]);
        const pending = list.read(NOW);
        list.add([second]);
        (await pending)();
        expect(names(list)).toEqual(newestFirstNames);
      });
    });

    it("lead with the newer after a reload", async () => {
      const { list, first, readAt } = makeList();
      first.mockResolvedValueOnce([newer, older]);
      await readAt(NOW);
      expect(names(list)).toEqual(newestFirstNames);
    });

    it("lose the older first at the cap", () => {
      const { list } = makeList();
      const later = [1, 2, 3, 4].map((i) => reading(`later-${i}`, NOW + i * MINUTE));
      list.add([newer, ...later]);

      list.addCreated([older]);

      expect(list.rows).toHaveLength(5);
      expect(names(list)).toContain("a-uploaded");
      expect(names(list)).not.toContain("f-uploaded");
    });

    it("keep the order of arrival when one has no record id", () => {
      const { list } = makeList();
      const { recordId: _, ...unnamed } = older;
      list.add([newer]);

      list.addCreated([unnamed as Entry]);
      expect(names(list)).toEqual(["f-uploaded", "a-uploaded"]);

      list.replace({ ...newer, sgv: 141 });
      expect(names(list)).toEqual(["f-uploaded", "a-uploaded"]);
    });
  });

  it("moves an entry whose replacement has another time", () => {
    const { list } = makeList();
    list.add([reading("a", NOW), reading("b", NOW - MINUTE)]);

    list.replace(reading("b", NOW + MINUTE));

    expect(names(list)).toEqual(["b", "a"]);
  });

  it("repeats its own first read until one answers, then reads what follows", async () => {
    const { list, read, first, readAt } = makeList();
    first.mockRejectedValueOnce(offline());

    await readAt(NOW);
    expect(list.failed).toBe(true);
    await readAt(NOW + MINUTE);
    expect(list.failed).toBe(false);
    expect(first.mock.calls).toEqual([["2026-10-20T09:00:00.000Z"], ["2026-10-20T09:00:00.000Z"]]);
    expect(read).not.toHaveBeenCalled();
    await readAt(NOW + 2 * MINUTE);

    expect(first).toHaveBeenCalledTimes(2);
    expect(read).toHaveBeenCalledOnce();
  });

  it("reads the last day, and keeps its live readings, after more than a day without a read", async () => {
    const { list, read, first, readAt } = makeList();
    first.mockResolvedValueOnce([reading("a", NOW)]);
    await readAt(NOW);
    list.add([reading("live", NOW + 10 * HOUR)]);
    first.mockResolvedValueOnce([
      reading("live", NOW + 10 * HOUR),
      reading("missed", NOW + 8 * HOUR),
    ]);

    await readAt(NOW + 30 * HOUR);

    expect(first).toHaveBeenLastCalledWith("2026-10-20T18:00:00.000Z");
    expect(read).not.toHaveBeenCalled();
    expect(names(list)).toEqual(["live", "missed"]);
  });

  it("keeps the live readings that came while its first read kept failing", async () => {
    const { list, first, readAt } = makeList();
    first.mockRejectedValueOnce(offline());
    await readAt(NOW);
    list.add([reading("live", NOW + HOUR)]);
    first.mockResolvedValueOnce([reading("live", NOW + HOUR)]);

    await readAt(NOW + 6 * HOUR);

    expect(first).toHaveBeenLastCalledWith("2026-10-20T09:00:00.000Z");
    expect(names(list)).toEqual(["live"]);
  });

  it("drops a live reading stamped a few minutes ahead once a read shows it is deleted", async () => {
    const { list, read, readAt } = makeList();
    await readAt(NOW);
    list.add([reading("ahead", NOW + 4 * MINUTE)]);

    read.mockResolvedValueOnce([reading("ahead", NOW + 4 * MINUTE)]);
    await readAt(NOW + MINUTE);
    expect(names(list)).toEqual(["ahead"]);
    await readAt(NOW + 2 * MINUTE);

    expect(names(list)).toEqual([]);
  });

  it("keeps a live reading stamped past the end of a read", async () => {
    const { list, readAt } = makeList();
    await readAt(NOW);
    list.add([reading("ahead", NOW + 8 * MINUTE)]);

    await readAt(NOW + MINUTE);

    expect(names(list)).toEqual(["ahead"]);
  });

  describe("says whether it revised the readings a chart drew", () => {
    async function holding() {
      const made = makeList();
      made.first.mockResolvedValueOnce([reading("b", NOW), reading("a", NOW - 5 * MINUTE)]);
      await made.readAt(NOW);
      return { ...made, before: made.list.rows };
    }

    it("not for a new one, nor for one that only another field changed of", async () => {
      const { list, before } = await holding();
      expect(list.revises(before)).toBe(false);

      list.addCreated([reading("c", NOW + MINUTE)]);
      list.replace({ ...reading("a", NOW - 5 * MINUTE), createdAt: "2026-10-20T12:00:00Z" });

      expect(list.revises(before)).toBe(false);
    });

    it.each([
      ["NONE", "None"],
      ["NOT COMPUTABLE", "NotComputable"],
      ["RATE OUT OF RANGE", "RateOutOfRange"],
      ["Flat", "Flat"],
    ])("not for a live %s that a read spells %s", async (live, read) => {
      const { list } = await holding();
      list.replace({ ...reading("b", NOW), direction: live });
      const before = list.rows;

      list.replace({ ...reading("b", NOW), direction: read });

      expect(list.revises(before)).toBe(false);
    });

    it.each([
      ["value", { sgv: 60 }],
      ["time", { mills: NOW - 6 * MINUTE }],
      ["direction", { direction: "SingleDown" }],
      ["unsmoothed value", { unsmoothedBehindMgdl: 131 }],
      ["side of the sensor's range", { outsideSensorRange: "Below" as const }],
    ])("for a change of its %s", async (_field, change) => {
      const { list, before } = await holding();

      list.replace({ ...reading("b", NOW), ...change } as Entry);

      expect(list.revises(before)).toBe(true);
    });

    it("for a delete, also of the only ones", async () => {
      const { list, before } = await holding();
      list.remove(reading("b", NOW));
      expect(list.revises(before)).toBe(true);

      list.remove(reading("a", NOW - 5 * MINUTE));
      expect(list.revises(before)).toBe(true);
    });

    it("not for one that left the list for its cap", async () => {
      const { list, before } = await holding();

      list.rows = [reading("c", NOW + MINUTE), reading("b", NOW)];

      expect(list.revises(before)).toBe(false);
    });
  });

  it("keeps a live finger-stick, which no read serves, when a read answers", async () => {
    const { list, first, readAt } = makeList();
    list.add([{ _id: "stick", type: "mbg", mills: NOW - MINUTE } as Entry]);
    first.mockResolvedValueOnce([reading("a", NOW - 2 * MINUTE)]);

    await readAt(NOW);
    await readAt(NOW + MINUTE);

    expect(names(list)).toContain("stick");
  });

  it("keeps the older readings its first read tops a quiet window up with", async () => {
    const { list, first, readAt } = makeList();
    first.mockResolvedValueOnce([reading("quiet", NOW - 48 * HOUR)]);

    await readAt(NOW);

    expect(names(list)).toEqual(["quiet"]);
  });

  it("takes one reading under two ids as one, in a read and among live creates", async () => {
    const { list, first, readAt } = makeList();
    first.mockResolvedValueOnce([reading("a", NOW)]);
    await readAt(NOW);

    list.addCreated([reading("b", NOW), reading("c", NOW + MINUTE)]);

    expect(names(list)).toEqual(["c", "a"]);
  });

  it("keeps the entries its read does not serve", async () => {
    const { list, first, read, readAt } = makeList();
    first.mockResolvedValueOnce([reading("a", NOW)]);
    await readAt(NOW);
    list.add([{ _id: "meter", type: "mbg", mbg: 110, mills: NOW } as Entry]);
    read.mockResolvedValueOnce([]);

    await readAt(NOW + MINUTE);

    expect(names(list)).toEqual(["meter"]);
  });

  it("keeps an update that came during a read which brings the reading's old value", async () => {
    const { list, first, read, readAt } = makeList();
    first.mockResolvedValueOnce([]);
    await readAt(NOW);
    let answer!: (entries: Entry[]) => void;
    read.mockReturnValueOnce(new Promise((resolve) => (answer = resolve)));
    const pending = list.read(NOW + MINUTE);

    list.replace(reading("a", NOW, 130));
    answer([reading("a", NOW, 120)]);
    (await pending)();

    expect(list.rows).toEqual([reading("a", NOW, 130)]);
  });

  it("replaces and removes only the entry an event names by its id", () => {
    const { list } = makeList();
    list.add([reading("a", NOW, 100), reading("b", NOW, 110)]);

    expect(list.replace(reading("a", NOW, 110))).toBe(true);
    expect(list.replace(reading("other", NOW, 110))).toBe(false);
    list.remove(reading("b", NOW, 110));

    expect(list.rows).toEqual([reading("a", NOW, 110)]);
  });
});

// SensorGlucoseEntryReadTests holds the same ids and compares them with PostgreSQL's order.
it("sorts record ids as the server does", () => {
  const ids = [
    "ffffffff-0000-7000-8000-000000000000",
    "80000000-0000-7000-8000-000000000000",
    "7fffffff-ffff-7fff-bfff-ffffffffffff",
    "0198c2a4-ff00-7000-8000-000000000000",
    "0198c2a4-00ff-7fff-8000-000000000000",
    "0198c2a4-00ff-7001-8000-000000000000",
    "0198c2a4-00ff-7000-bf00-000000000000",
    "0198c2a4-00ff-7000-80ff-000000000000",
    "0198c2a4-00ff-7000-8000-a00000000000",
    "0198c2a4-00ff-7000-8000-900000000000",
    "0198c2a4-00ff-7000-8000-000000000001",
  ];
  const rows = ids.map((id) => row(id, NOW)).reverse();

  expect(newestFirst(rows, (held) => held.id).map((held) => held.id)).toEqual(ids);
});
