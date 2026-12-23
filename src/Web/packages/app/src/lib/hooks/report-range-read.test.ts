import {
  pendingQuery,
  remoteQuery,
  remoteQueryError,
  type RemoteQueryStub,
} from "#lib/test-stubs/remote-resource.js";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { Read } from "./report-range-read";

const range = vi.hoisted(() => ({
  read: undefined as unknown as Read<{ startDate: string; endDate: string }>,
  asked: [] as unknown[],
}));

vi.mock("#lib/api/reports.remote.js", () => ({
  getReportRange: (input: unknown) => {
    range.asked.push(input);
    return range.read;
  },
}));

const { allOf, readOverReportRange, refusedAs } = await import("./report-range-read");

const WINDOW = { startDate: "2026-03-01T00:00:00.000Z", endDate: "2026-03-14T23:59:59.999Z" };

function watched<T>(query: RemoteQueryStub<T>): Read<T> {
  vi.spyOn(query, "refresh");
  return query as Read<T>;
}

function settled<T>(current: T): Read<T> {
  return watched(remoteQuery(() => current, { refresh: () => {} }));
}

function pending<T>(): Read<T> {
  return watched(pendingQuery<T>());
}

function failed<T>(error: unknown): Read<T> {
  return watched(remoteQueryError<T>(error));
}

beforeEach(() => {
  range.asked = [];
});

describe("readOverReportRange", () => {
  it("asks for the window of the page's input with the report's default", () => {
    range.read = pending();

    readOverReportRange({ days: 14 }, () => settled({}), { defaultDays: 14 });

    expect(range.asked).toEqual([{ days: 14, defaultDays: 14 }]);
  });

  it("reads nothing until the window has resolved", () => {
    range.read = pending();
    const read = vi.fn(() => settled({}));

    const result = readOverReportRange({ days: 7 }, read);

    expect(read).not.toHaveBeenCalled();
    expect(result.loading).toBe(true);
    expect(result.current).toBeUndefined();
  });

  it("passes the error of a window that could not be resolved", () => {
    const refusal = { status: 400 };
    range.read = failed(refusal);

    expect(readOverReportRange({ days: 7 }, () => settled({})).error).toBe(refusal);
  });

  it("reads the figures over the resolved window and states that window as the date range", () => {
    range.read = settled({ ...WINDOW, reachesToday: true });
    const read = vi.fn((_window: typeof WINDOW) => settled({ mean: 140 }));

    const result = readOverReportRange({ days: 14 }, read);

    expect(read).toHaveBeenCalledExactlyOnceWith(WINDOW);
    expect(result.current).toMatchObject({
      mean: 140,
      dateRange: { from: WINDOW.startDate, to: WINDOW.endDate },
    });
    expect(result.current?.dateRange.lastUpdated).toEqual(expect.any(String));
  });

  it("refreshes the figures, not the window", () => {
    range.read = settled(WINDOW);
    const figures = settled({ mean: 140 });

    readOverReportRange({ days: 14 }, () => figures).refresh();

    expect(figures.refresh).toHaveBeenCalledOnce();
    expect(range.read.refresh).not.toHaveBeenCalled();
  });
});

describe("allOf", () => {
  it("has a value only once every read has one", () => {
    const a = settled(1);
    const combine = () => ({ a: a.current });

    expect(allOf([a, pending<number>()], combine).current).toBeUndefined();
    expect(allOf([a, settled("two")], combine).current).toEqual({ a: 1 });
  });

  it("loads while any read loads and carries the first error", () => {
    const error = new Error("down");

    expect(allOf([settled(1), pending<number>()], () => 0).loading).toBe(true);
    expect(allOf([settled(1), failed<number>(error)], () => 0).error).toBe(error);
  });

  it("refreshes every read", () => {
    const a = settled(1);
    const b = settled(2);

    allOf([a, b], () => 0).refresh();

    expect(a.refresh).toHaveBeenCalledOnce();
    expect(b.refresh).toHaveBeenCalledOnce();
  });
});

describe("refusedAs", () => {
  it.each([401, 403])("reads a %s as the fallback", (status) => {
    const result = refusedAs(failed<string[]>({ status }), []);

    expect(result.current).toEqual([]);
    expect(result.error).toBeUndefined();
  });

  it("keeps every other failure", () => {
    const error = { status: 500 };

    expect(refusedAs(failed<string[]>(error), []).error).toBe(error);
  });
});
