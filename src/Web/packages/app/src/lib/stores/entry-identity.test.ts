import { describe, expect, it } from "vitest";
import type { Entry } from "#lib/websocket/types.js";
import { namedEntry, unseenEntries } from "./entry-identity";

const entry = (_id: string | undefined, mills: number | undefined, sgv: number): Entry =>
  ({ _id, type: "sgv", mills, sgv }) as Entry;

describe("namedEntry", () => {
  it("names an entry by its reading when the event carries no id", () => {
    const named = namedEntry(entry(undefined, 1_000, 120));

    expect(named(entry("a", 1_000, 120))).toBe(true);
    expect(named(entry("a", 2_000, 120))).toBe(false);
    expect(named(entry("a", 1_000, 121))).toBe(false);
  });

  it("names no entry when the event carries neither an id nor a time", () => {
    const named = namedEntry({} as Entry);

    expect(named({} as Entry)).toBe(false);
    expect(named(entry("a", undefined, 120))).toBe(false);
  });
});

describe("unseenEntries", () => {
  it("takes one entry of a batch that names it twice, by its id or by its reading", () => {
    const pending = [
      entry("a", 1_000, 120),
      entry("a", 1_000, 125),
      entry("b", 2_000, 130),
      entry("c", 2_000, 130),
    ];

    expect(unseenEntries([], pending).map(({ _id }) => _id)).toEqual(["a", "b"]);
  });
});
