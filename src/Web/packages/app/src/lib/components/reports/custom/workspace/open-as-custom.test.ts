import { describe, expect, it } from "vitest";
import { openAsCustomQuery, openRequest, specOver, withoutRequest } from "./open-as-custom.js";

const agp = {
  name: "Ambulatory glucose profile",
  spec: { version: 1, title: "Ambulatory glucose profile, last 14 days", range: { hours: 336 }, panels: [{ id: "figures" }] },
};

describe("opening a report page as a custom report", () => {
  it("names the ready-made report and the page's dates, or its days when it has no dates", () => {
    expect(openAsCustomQuery("agp", { days: 14, from: "2026-11-01", to: "2026-11-14" })).toBe(
      "?template=agp&from=2026-11-01&to=2026-11-14"
    );
    expect(openAsCustomQuery("agp", { days: 30 })).toBe("?template=agp&days=30");
    expect(openAsCustomQuery("agp", {})).toBe("?template=agp");
  });

  it("reads back what it wrote, and leaves out a range it cannot read", () => {
    expect(openRequest(new URLSearchParams("template=agp&from=2026-11-01&to=2026-11-14"))).toEqual({
      template: "agp",
      days: null,
      from: "2026-11-01",
      to: "2026-11-14",
    });
    expect(openRequest(new URLSearchParams("template=agp&days=30"))).toEqual({ template: "agp", days: 30, from: null, to: null });
    expect(openRequest(new URLSearchParams("template=agp&days=-3&from=2026-11-14&to=2026-11-01"))).toEqual({
      template: "agp",
      days: null,
      from: null,
      to: null,
    });
    expect(openRequest(new URLSearchParams("days=30"))).toBeNull();
  });

  it("carries the page's days to the report, under the report's own name", () => {
    expect(specOver(agp, { template: "agp", days: 30, from: null, to: null })).toEqual({
      ...agp.spec,
      title: "Ambulatory glucose profile",
      range: { hours: 720 },
    });
  });

  it("carries the page's dates as the local days they name, the last one counted", () => {
    const spec = specOver(agp, { template: "agp", days: null, from: "2026-11-01", to: "2026-11-14" }) as {
      range: { from: string; to: string };
    };

    expect(spec.range.from.slice(0, 10)).toBe("2026-11-01");
    expect(spec.range.to.slice(0, 10)).toBe("2026-11-15");
    expect(new Date(spec.range.from).getTime()).toBe(new Date(2026, 10, 1).getTime());
    expect(new Date(spec.range.to).getTime()).toBe(new Date(2026, 10, 15).getTime());
  });

  it("keeps the report as it is made when the page gives no range", () => {
    expect(specOver(agp, { template: "agp", days: null, from: null, to: null })).toEqual(agp.spec);
  });

  it("leaves the page's other parameters once the hand-off is read", () => {
    expect(withoutRequest({ pathname: "/reports/custom/new", search: "?template=agp&days=30&tab=x", hash: "" })).toBe(
      "/reports/custom/new?tab=x"
    );
    expect(withoutRequest({ pathname: "/reports/custom/new", search: "?template=agp", hash: "" })).toBe("/reports/custom/new");
  });
});
