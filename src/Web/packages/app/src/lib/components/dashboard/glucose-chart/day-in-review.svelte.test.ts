import { afterEach, describe, expect, it } from "vitest";
import { page } from "$app/state";
import { chartTimeHref, dayInReviewHref, dayReport } from "./day-in-review";

describe("the address of Day in Review", () => {
  it("names the viewer's calendar day of a time where the patient's zone is not known", () => {
    expect(dayInReviewHref(new Date(2026, 1, 3, 23, 59))).toBe(
      "/reports/day-in-review?date=2026-02-03"
    );
    expect(dayInReviewHref(new Date(2026, 1, 3).getTime())).toBe(
      "/reports/day-in-review?date=2026-02-03"
    );
  });

  describe("for a viewer whose date differs from the patient's", () => {
    const { data } = page;
    afterEach(() => Object.assign(page, { data }));

    it.each([
      ["Pacific/Kiritimati", "2026-03-16"],
      ["Pacific/Niue", "2026-03-14"],
    ])("names the patient's day of a time in %s", (reportTimeZone, day) => {
      Object.assign(page, { data: { reportTimeZone } });
      const at = Date.UTC(2026, 2, 15, 10, 30);

      expect(dayInReviewHref(at)).toBe(`/reports/day-in-review?date=${day}`);
      expect(dayInReviewHref(new Date(at))).toBe(`/reports/day-in-review?date=${day}`);
      expect(dayInReviewHref("2026-03-15")).toBe("/reports/day-in-review?date=2026-03-15");
    });
  });

  it("names no day without a time", () => {
    expect(dayInReviewHref()).toBe("/reports/day-in-review");
  });
});

describe("the link of a chart's time label", () => {
  const { url, data } = page;
  afterEach(() => Object.assign(page, { url, data }));
  const viewer = (effectivePermissions: string[] | undefined, path = "/") =>
    Object.assign(page, {
      url: new URL(path, "http://localhost"),
      data: { effectivePermissions, user: {} },
    });

  it("is offered to a viewer who may open the report", () => {
    viewer(["*"]);
    expect(chartTimeHref()?.(new Date(2026, 1, 3))).toBe("/reports/day-in-review?date=2026-02-03");
  });

  it.each([[["glucose.read", "reports.read"]], [undefined]])(
    "is not offered to a viewer with the scopes %s",
    (scopes) => {
      viewer(scopes);
      expect(chartTimeHref()).toBeUndefined();
    }
  );

  it("is not offered on the report itself", () => {
    viewer(["*"], "/reports/day-in-review?date=2026-02-03");
    expect(chartTimeHref()).toBeUndefined();
  });
});

describe("the report a day opens", () => {
  const { data } = page;
  afterEach(() => Object.assign(page, { data }));
  const REVIEW = ["glucose.read", "treatments.read", "devices.read", "reports.read"];
  const READINGS = "/reports/readings?from=2026-02-03&to=2026-02-03&isDefault=false";
  const opened = (effectivePermissions: string[] | undefined, viewer: object) => {
    Object.assign(page, { data: { effectivePermissions, ...viewer } });
    const report = dayReport();
    return report && [report.opens, report.href("2026-02-03")];
  };

  describe.each([
    ["a member", { user: {} }],
    ["a public share", { user: null, isShareHost: true }],
  ])("for %s", (_who, viewer) => {
    it("is Day in Review with all that it needs", () => {
      expect(opened(REVIEW, viewer)).toEqual(["review", "/reports/day-in-review?date=2026-02-03"]);
    });

    it.each(["treatments.read", "devices.read", "reports.read"])(
      "is the day's readings without %s",
      (missing) => {
        const scopes = REVIEW.filter((scope) => scope !== missing);
        expect(opened(scopes, viewer)).toEqual(["readings", READINGS]);
      }
    );

    it("is none without glucose, or with an unknown grant", () => {
      expect(opened(REVIEW.slice(1), viewer)).toBeUndefined();
      expect(opened(undefined, viewer)).toBeUndefined();
    });
  });
});
