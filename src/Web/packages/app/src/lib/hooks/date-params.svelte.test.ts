import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { flushSync } from "svelte";
import { goto } from "$app/navigation";
import { page } from "$app/state";
import { livePage, reloadPageData } from "#lib/test-stubs/live-page.js";
import { resolveDayRange } from "#lib/utils/date-range.js";
import { useDateParams } from "./date-params.svelte";

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto: vi.fn(() => Promise.resolve()),
}));

function targetOf(call: unknown[]): URLSearchParams {
  return new URL(String(call[0]), "http://localhost").searchParams;
}

function seedingCalls(): URLSearchParams[] {
  return vi
    .mocked(goto)
    .mock.calls.map(targetOf)
    .filter((url) => url.has("from"));
}

describe("useDateParams", () => {
  let dispose: () => void;
  let params: ReturnType<typeof useDateParams>;

  function mount(url: string, defaultDays: number) {
    page.url = new URL(url) as typeof page.url;
    page.shallow = null;
    vi.mocked(goto).mockClear();
    dispose = $effect.root(() => {
      params = useDateParams(defaultDays);
    });
    flushSync();
  }

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ["Date"] });
    vi.setSystemTime(new Date(2026, 2, 15, 12));
  });

  afterEach(() => {
    dispose();
    vi.useRealTimers();
  });

  describe("with a range in the URL", () => {
    beforeEach(() => {
      mount("http://localhost/reports?days=7&from=2026-01-01&to=2026-01-07&isDefault=true", 7);
      vi.mocked(goto).mockClear();
    });

    it("changes the day range in one navigation", () => {
      params.setDayRange(30);

      expect(goto).toHaveBeenCalledTimes(1);
      const url = targetOf(vi.mocked(goto).mock.calls[0]);
      expect(url.get("days")).toBe("30");
      expect(url.get("from")).toBe("2026-02-14");
      expect(url.get("to")).toBe("2026-03-15");
      expect(url.get("isDefault")).toBe("false");
    });

    it("sets a custom range in one navigation and drops days", () => {
      params.setCustomRange("2026-02-01", "2026-02-10");

      expect(goto).toHaveBeenCalledTimes(1);
      const url = targetOf(vi.mocked(goto).mock.calls[0]);
      expect(url.has("days")).toBe(false);
      expect(url.get("from")).toBe("2026-02-01");
      expect(url.get("to")).toBe("2026-02-10");
      expect(url.get("isDefault")).toBe("false");
    });

    it("resets to the default range in one navigation", () => {
      params.setCustomRange("2026-02-01", "2026-02-10");
      vi.mocked(goto).mockClear();

      params.reset();

      expect(goto).toHaveBeenCalledTimes(1);
      const url = targetOf(vi.mocked(goto).mock.calls[0]);
      expect(url.get("days")).toBe("7");
      expect(url.get("from")).toBe("2026-03-09");
      expect(url.get("to")).toBe("2026-03-15");
      expect(url.get("isDefault")).toBe("true");
    });

    it("seeds a report default in one navigation", () => {
      params._setDefaultDayRange(30);

      expect(goto).toHaveBeenCalledTimes(1);
      const url = targetOf(vi.mocked(goto).mock.calls[0]);
      expect(url.get("days")).toBe("30");
      expect(url.get("from")).toBe("2026-02-14");
      expect(url.get("to")).toBe("2026-03-15");
      expect(url.get("isDefault")).toBe("true");
    });
  });

  describe("on an address that shallow routing changed", () => {
    const SHOWN = "http://localhost/reports?category=bolus";
    const shallow = (url: string) => ({ params: null, route: null, url: new URL(url) });
    const names = (call: unknown[]) => [...targetOf(call).keys()].sort();

    afterEach(() => {
      page.shallow = null;
    });

    it("writes a range without the parameter that a page dropped, and with the one it added", () => {
      livePage("http://localhost/reports?days=7&isDefault=false&edit=1");
      vi.mocked(goto).mockClear();
      dispose = $effect.root(() => {
        params = useDateParams(7);
      });
      flushSync();
      page.shallow = shallow(`${SHOWN}&days=7&isDefault=false`);
      flushSync();
      vi.mocked(goto).mockClear();

      params.setDayRange(30);

      expect(goto).toHaveBeenCalledTimes(1);
      expect(names(vi.mocked(goto).mock.calls[0])).toEqual([
        "category",
        "days",
        "from",
        "isDefault",
        "to",
      ]);
    });

    it("keeps to it after a reload of the page data", () => {
      livePage("http://localhost/reports?days=7&isDefault=false&welcome=1");
      dispose = $effect.root(() => {
        params = useDateParams(7);
      });
      flushSync();
      page.shallow = shallow("http://localhost/reports?days=7&isDefault=false");
      flushSync();
      reloadPageData();
      flushSync();
      vi.mocked(goto).mockClear();

      params.setCustomRange("2026-02-01", "2026-02-10");

      expect(targetOf(vi.mocked(goto).mock.calls[0]).has("welcome")).toBe(false);
    });

    it("seeds the default range onto it", () => {
      page.url = new URL("http://localhost/reports?welcome=1");
      page.shallow = shallow(SHOWN);
      vi.mocked(goto).mockClear();
      dispose = $effect.root(() => {
        params = useDateParams(14);
      });
      flushSync();

      const calls = vi.mocked(goto).mock.calls.map(targetOf);
      expect(calls.length).toBeGreaterThan(0);
      for (const call of calls) {
        expect(call.has("welcome")).toBe(false);
        expect(call.get("category")).toBe("bolus");
      }
    });
  });

  describe("seeding on init", () => {
    it("adjusts a differing default in one navigation", () => {
      mount("http://localhost/reports?days=7&isDefault=true", 30);

      const calls = seedingCalls();
      expect(calls).toHaveLength(1);
      expect(calls[0].get("days")).toBe("30");
      expect(calls[0].get("from")).toBe("2026-02-14");
      expect(calls[0].get("to")).toBe("2026-03-15");
      expect(calls[0].get("isDefault")).toBe("true");
    });

    it("fills a bare URL in one navigation", () => {
      mount("http://localhost/reports", 14);

      const calls = seedingCalls();
      expect(calls).toHaveLength(1);
      expect(calls[0].get("days")).toBe("14");
      expect(calls[0].get("from")).toBe("2026-03-02");
      expect(calls[0].get("to")).toBe("2026-03-15");
      expect(calls[0].get("isDefault")).toBe("true");
    });
  });

  describe("for a patient whose date is not the viewer's", () => {
    // Kiritimati is 25 hours ahead of Niue, so one of the two is never on the viewer's date.
    const now = Date.UTC(2026, 2, 15, 10, 30);
    const zones = [
      { zone: "Pacific/Kiritimati", today: "2026-03-16", weekAgo: "2026-03-10" },
      { zone: "Pacific/Niue", today: "2026-03-14", weekAgo: "2026-03-08" },
    ];

    beforeEach(() => {
      vi.setSystemTime(now);
    });

    afterEach(() => {
      page.data = {};
    });

    it.each(zones)("ends relative ranges on the patient's day in $zone", (at) => {
      page.data = { reportTimeZone: at.zone };
      const week = { from: at.weekAgo, to: at.today };

      mount("http://localhost/reports?days=7&isDefault=false", 14);
      expect({ from: params.fromDay, to: params.toDay }).toEqual(week);
      expect(params.dateRangeInput).toEqual({ days: 7, ...week });
      // What `resolveReportRange` makes of the same URL.
      expect(resolveDayRange({ days: 7 }, 14, at.zone)).toEqual(week);
      dispose();

      mount("http://localhost/reports", 7);
      expect(params.dateRangeInput).toEqual({ days: 7, ...week });
      expect(seedingCalls()[0].get("to")).toBe(at.today);

      expect(params.dayRangeWrite(7)).toEqual({ days: 7, ...week, isDefault: false });
      expect(params.resetWrite()).toEqual({ days: 7, ...week, isDefault: true });
    });

    it("keeps the dates a URL names", () => {
      page.data = { reportTimeZone: "Pacific/Kiritimati" };
      mount("http://localhost/reports?from=2026-01-01&to=2026-01-07&isDefault=false", 7);

      expect(params.dateRangeInput).toEqual({ from: "2026-01-01", to: "2026-01-07" });
    });

    it("falls back to the report's own window when the dates cannot be read", () => {
      page.data = { reportTimeZone: "Pacific/Kiritimati" };
      mount("http://localhost/reports?from=soon&to=later&isDefault=false", 7);

      expect(params.dateRangeInput).toEqual({ from: "2026-03-10", to: "2026-03-16" });
    });
  });
});
