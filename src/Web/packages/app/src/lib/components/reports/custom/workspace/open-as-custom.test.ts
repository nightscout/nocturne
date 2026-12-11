import { describe, expect, it } from "vitest";
import { openAsCustomQuery, openRequest, specOver, withoutRequest } from "./open-as-custom.js";

const agp = {
  name: "Ambulatory glucose profile",
  spec: {
    version: 1,
    title: "Ambulatory glucose profile, last 14 days",
    range: { hours: 336 },
    panels: [{ id: "figures" }],
  },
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
      periods: null,
    });
    expect(openRequest(new URLSearchParams("template=agp&days=30"))).toEqual({
      template: "agp",
      days: 30,
      from: null,
      to: null,
      periods: null,
    });
    expect(
      openRequest(new URLSearchParams("template=agp&days=-3&from=2026-11-14&to=2026-11-01"))
    ).toEqual({
      template: "agp",
      days: null,
      from: null,
      to: null,
      periods: null,
    });
    expect(openRequest(new URLSearchParams("days=30"))).toBeNull();
  });

  it("carries the page's days to the report, under the report's own name", () => {
    expect(
      specOver(agp, { template: "agp", days: 30, from: null, to: null, periods: null })
    ).toEqual({
      ...agp.spec,
      title: "Ambulatory glucose profile",
      range: { hours: 720 },
    });
  });

  it("carries the page's dates as the local days they name, the last one counted", () => {
    const spec = specOver(agp, {
      template: "agp",
      days: null,
      from: "2026-11-01",
      to: "2026-11-14",
      periods: null,
    }) as {
      range: { from: string; to: string };
    };

    expect(spec.range.from.slice(0, 10)).toBe("2026-11-01");
    expect(spec.range.to.slice(0, 10)).toBe("2026-11-15");
    expect(new Date(spec.range.from).getTime()).toBe(new Date(2026, 10, 1).getTime());
    expect(new Date(spec.range.to).getTime()).toBe(new Date(2026, 10, 15).getTime());
  });

  it("keeps the report as it is made when the page gives no range", () => {
    expect(
      specOver(agp, { template: "agp", days: null, from: null, to: null, periods: null })
    ).toEqual(agp.spec);
  });

  it("names a comparison's periods and their names, or its preset, and reads them back", () => {
    const periods = {
      a: { from: "2026-10-01", to: "2026-10-14", label: " Before " },
      b: { from: "2026-10-15", to: "2026-10-28", label: "" },
    };
    const query = openAsCustomQuery("comparison", {}, periods);

    expect(query).toBe(
      "?template=comparison&aFrom=2026-10-01&aTo=2026-10-14&aLabel=Before&bFrom=2026-10-15&bTo=2026-10-28"
    );
    expect(openRequest(new URLSearchParams(query))?.periods).toEqual({
      a: { from: "2026-10-01", to: "2026-10-14", label: "Before" },
      b: { from: "2026-10-15", to: "2026-10-28" },
    });
    expect(openAsCustomQuery("comparison", {}, { preset: "last7-prior7" })).toBe(
      "?template=comparison&preset=last7-prior7"
    );
    expect(
      openRequest(new URLSearchParams("template=comparison&preset=last7-prior7"))?.periods
    ).toEqual({ preset: "last7-prior7" });
  });

  it("falls back to the preset when a period cannot be read, and to the report's own periods without one", () => {
    const read = (query: string) =>
      openRequest(new URLSearchParams(`template=comparison&${query}`))?.periods;

    expect(
      read("preset=last30-prior30&aFrom=2026-10-14&aTo=2026-10-01&bFrom=2026-10-15&bTo=2026-10-28")
    ).toEqual({ preset: "last30-prior30" });
    expect(read("aFrom=2026-10-01&aTo=2026-10-14")).toBeNull();
    expect(read("preset=custom")).toBeNull();
  });

  it("puts the periods in place of each comparison's own, under the report's own name", () => {
    const comparison = {
      name: "Period comparison",
      spec: {
        version: 1,
        title: "Last 14 days against the 14 before",
        panels: [
          {
            id: "comparison",
            kind: "comparison",
            dataset: { name: "period_comparison", preset: "last14-prior14" },
          },
          { id: "other", dataset: { name: "glucose_statistics" } },
        ],
      },
    };
    const periods = {
      a: { from: "2026-10-01", to: "2026-10-14" },
      b: { from: "2026-10-15", to: "2026-10-28", label: "After" },
    };

    expect(
      specOver(comparison, { template: "comparison", days: null, from: null, to: null, periods })
    ).toEqual({
      version: 1,
      title: "Period comparison",
      panels: [
        {
          id: "comparison",
          kind: "comparison",
          dataset: { name: "period_comparison", ...periods },
        },
        { id: "other", dataset: { name: "glucose_statistics" } },
      ],
    });
    expect(comparison.spec.panels[0].dataset).toEqual({
      name: "period_comparison",
      preset: "last14-prior14",
    });
  });

  it("leaves a comparison's parameters off the page once the hand-off is read", () => {
    expect(
      withoutRequest({
        pathname: "/reports/custom/new",
        search: "?template=comparison&preset=x&aFrom=1&aTo=2&aLabel=A&bFrom=3&bTo=4&bLabel=B&tab=x",
        hash: "",
      })
    ).toBe("/reports/custom/new?tab=x");
  });

  it("leaves the page's other parameters once the hand-off is read", () => {
    expect(
      withoutRequest({
        pathname: "/reports/custom/new",
        search: "?template=agp&days=30&tab=x",
        hash: "",
      })
    ).toBe("/reports/custom/new?tab=x");
    expect(
      withoutRequest({ pathname: "/reports/custom/new", search: "?template=agp", hash: "" })
    ).toBe("/reports/custom/new");
  });
});
