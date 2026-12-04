import { describe, expect, it } from "vitest";
import { spansInDomain } from "./visible-spans.js";

const at = (minutes: number) => new Date(Date.UTC(2026, 0, 1, 0, minutes));
const span = (id: string, start: number, end: number) => ({
  id,
  displayStart: at(start),
  displayEnd: at(end),
});

describe("spansInDomain", () => {
  const spans = [
    span("before", 0, 10),
    span("into", 5, 20),
    span("inside", 12, 18),
    span("across", 0, 60),
    span("out-of", 25, 40),
    span("after", 31, 40),
  ];

  it("keeps every span that overlaps the domain and drops the rest", () => {
    const kept = spansInDomain(spans, [at(10), at(30)]).map((s) => s.id);
    expect(kept).toEqual(["into", "inside", "across", "out-of"]);
  });

  it("drops a span that only touches an edge of the domain", () => {
    expect(spansInDomain([span("ends-at-from", 0, 10)], [at(10), at(30)])).toEqual([]);
    expect(spansInDomain([span("starts-at-to", 30, 40)], [at(10), at(30)])).toEqual([]);
  });

  it("reads a domain given in epoch milliseconds", () => {
    const kept = spansInDomain(spans, [at(10).getTime(), at(30).getTime()]);
    expect(kept.map((s) => s.id)).toEqual(["into", "inside", "across", "out-of"]);
  });
});
