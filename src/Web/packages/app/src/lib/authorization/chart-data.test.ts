import { describe, expect, it } from "vitest";
import { chartRefused } from "./chart-data";

describe("chartRefused", () => {
  it.each([["glucose.read"], ["treatments.read"], ["devices.readwrite"], ["food.read"], ["*"]])(
    "is false for a viewer with %s",
    (scope) => {
      expect(chartRefused(["alerts.read", scope])).toBe(false);
    }
  );

  it("is true for a viewer whose every scope the endpoint refuses", () => {
    expect(chartRefused(["alerts.read", "reports.read"])).toBe(true);
  });

  it("is false when the grant could not be read", () => {
    expect(chartRefused([])).toBe(false);
    expect(chartRefused(undefined)).toBe(false);
  });
});
