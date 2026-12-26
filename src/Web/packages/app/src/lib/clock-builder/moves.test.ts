import { describe, expect, it } from "vitest";
import { elementPlace, moveElement, type MoveDirection } from "./moves";
import type { InternalRow } from "./types";

/** Rows by the ids of their elements; `*` marks a background chart. */
const rowsOf = (...rows: string[][]): InternalRow[] =>
  rows.map((ids, i) => ({
    _id: `row-${i}`,
    elements: ids.map((id) =>
      id.startsWith("*")
        ? { _id: id, type: "chart", chartConfig: { asBackground: true } }
        : { _id: id, type: "text" }
    ),
  }));

const move = (rows: string[][], id: string, direction: MoveDirection) =>
  moveElement(rowsOf(...rows), id, direction)?.map((row) => row.elements.map((e) => e._id)) ?? null;

describe("moveElement", () => {
  it("swaps with its neighbor and stops at the ends of the row", () => {
    expect(move([["a", "b", "c"]], "b", "left")).toEqual([["b", "a", "c"]]);
    expect(move([["a", "b", "c"]], "b", "right")).toEqual([["a", "c", "b"]]);
    expect(move([["a", "b"]], "a", "left")).toBeNull();
    expect(move([["a", "b"]], "b", "right")).toBeNull();
  });

  it("steps over a background chart, which has no place in the row", () => {
    expect(move([["a", "*bg", "b"]], "b", "left")).toEqual([["b", "*bg", "a"]]);
    expect(move([["*bg", "a"]], "a", "left")).toBeNull();
    expect(move([["a"], ["*bg", "b"]], "a", "down")).toEqual([["*bg", "a", "b"]]);
  });

  it("goes to the same place in the row above or below, or to its end", () => {
    expect(
      move(
        [
          ["a", "b"],
          ["c", "d", "e"],
        ],
        "b",
        "down"
      )
    ).toEqual([["a"], ["c", "b", "d", "e"]]);
    expect(move([["a"], ["b", "c"]], "c", "up")).toEqual([["a", "c"], ["b"]]);
  });

  it("removes the row it leaves empty, and keeps one that holds a background chart", () => {
    expect(move([["a"], ["b"]], "b", "up")).toEqual([["b", "a"]]);
    expect(move([["a"], ["*bg", "b"]], "b", "up")).toEqual([["b", "a"], ["*bg"]]);
  });

  it("makes a new row beyond the first and the last, unless the element is alone in its row", () => {
    expect(move([["a", "b"]], "b", "up")).toEqual([["b"], ["a"]]);
    expect(move([["a", "b"]], "a", "down")).toEqual([["b"], ["a"]]);
    expect(move([["a"], ["b"]], "a", "up")).toBeNull();
    expect(move([["a"], ["b"]], "b", "down")).toBeNull();
  });

  it("does not move a background chart or an element that is not there", () => {
    expect(move([["*bg", "a"]], "*bg", "right")).toBeNull();
    expect(move([["a", "b"]], "gone", "left")).toBeNull();
  });
});

describe("elementPlace", () => {
  it("counts the drawn elements only", () => {
    expect(elementPlace(rowsOf(["a"], ["*bg", "b", "c"]), "c")).toEqual({ row: 1, position: 1 });
    expect(elementPlace(rowsOf(["*bg"]), "*bg")).toBeNull();
  });
});
