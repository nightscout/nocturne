import { describe, expect, it, vi } from "vitest";
import type { ReportResult } from "@nocturne/charts/core";
import { runPeriods } from "./run-periods";

vi.mock("$app/state", () => ({ page: { data: { reportTimeZone: "UTC" } } }));

const at = (month: number, day: number) => Date.UTC(2026, month - 1, day);
const panel = (from: number, to: number, more: object = {}) => ({ window: { from, to }, ...more });
const run = (...panels: object[]) => ({ panels }) as unknown as ReportResult;
const spans = (report: ReportResult) =>
  runPeriods(report).map((p) => [p.from.getTime(), p.to.getTime()]);

describe("the periods a custom report's figures cover", () => {
  it("are one, without a name, where the panels' ranges meet", () => {
    const report = run(
      panel(at(3, 5), at(3, 9)),
      panel(at(3, 1), at(3, 5)),
      panel(at(3, 2), at(3, 3))
    );
    expect(runPeriods(report)).toEqual([
      { from: new Date(at(3, 1)), to: new Date(at(3, 9)), label: undefined },
    ]);
  });

  it("leave out the time between the two periods of a comparison", () => {
    const periods = [
      { from: at(9, 1), to: at(9, 15) },
      { from: at(3, 1), to: at(3, 15) },
    ];
    const report = run(panel(at(3, 1), at(9, 15), { periods }));
    expect(spans(report)).toEqual([
      [at(3, 1), at(3, 15)],
      [at(9, 1), at(9, 15)],
    ]);
    const [first, second] = runPeriods(report);
    expect(first.label).toContain("14");
    expect(first.label).not.toContain("15");
    expect(second.label).not.toBe(first.label);
  });

  it("are none for a comparison that was not made", () => {
    expect(runPeriods(run(panel(at(3, 1), at(9, 15), { periods: [] })))).toEqual([]);
  });

  it("stay within what the API answers for in one read", () => {
    const day = 86_400_000;
    const start = at(1, 1);
    const report = run(
      panel(start, start + 300 * day),
      panel(start + 300 * day, start + 390 * day)
    );
    expect(spans(report)).toEqual([
      [start, start + 300 * day],
      [start + 300 * day, start + 390 * day],
    ]);
  });

  it("are a chart's layers' own ranges", () => {
    const layers = [{ window: { from: at(3, 1), to: at(3, 2) } }];
    expect(spans(run(panel(at(1, 1), at(3, 2), { tracks: [{ layers }] })))).toEqual([
      [at(3, 1), at(3, 2)],
    ]);
  });

  it("are none for a run that cannot be read", () => {
    expect(runPeriods(null)).toEqual([]);
  });
});
