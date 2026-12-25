import { afterEach, describe, expect, it } from "vitest";
import { page } from "$app/state";
import { chartTimeHref, dayInReviewHref } from "./day-in-review";

describe("the address of Day in Review", () => {
  it("names the viewer's calendar day of a time", () => {
    expect(dayInReviewHref(new Date(2026, 1, 3, 23, 59))).toBe(
      "/reports/day-in-review?date=2026-02-03"
    );
    expect(dayInReviewHref(new Date(2026, 1, 3).getTime())).toBe(
      "/reports/day-in-review?date=2026-02-03"
    );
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
