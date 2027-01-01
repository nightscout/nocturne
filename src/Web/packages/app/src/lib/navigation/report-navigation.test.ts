import { describe, it, expect } from "vitest";
import {
  canOpenReport,
  reportCategories,
  visibleReportCategories,
  getSidebarReportItems,
  reportDescription,
  reportKeywordWords,
  reportKeywords,
  type ReportKeywordKey,
  reportSubRouteTitle,
  reportTitle,
  reportViewer,
  visibleReportSubRoutes,
  type ReportViewer,
  withEnglishWords,
  withheldFromShare,
} from "./report-navigation.svelte";

/** Seed-role grants, as `MemberScopeMiddleware` resolves them. */
const OWNER = ["*"];
const VIEWER = ["glucose.read", "reports.read", "device.notify", "device.actuate"];
/** A share link on its default categories. */
const GLUCOSE_ONLY_SHARE = ["glucose.read"];

function hrefs(viewer: ReportViewer): string[] {
  return visibleReportCategories(viewer)
    .flatMap((c) => c.reports)
    .map((r) => r.href);
}

const everyHref = reportCategories()
  .flatMap((c) => c.reports)
  .map((r) => r.href);

describe("reportCategories", () => {
  it("lists each destination once", () => {
    expect(new Set(everyHref).size).toBe(everyHref.length);
  });

  it("offers no report that only forwards to another page", () => {
    expect(everyHref).not.toContain("/reports/month-to-month");
  });

  it("names the year overview for what it shows on every surface", () => {
    const yearOverview = reportCategories()
      .flatMap((c) => c.reports)
      .find((r) => r.href === "/reports/year-overview");

    expect(yearOverview?.title).toBe("Year overview");
    expect(
      getSidebarReportItems({ grantedScopes: OWNER, anonymous: false }).find(
        (i) => i.href === "/reports/year-overview"
      )?.title
    ).toBe("Year overview");
  });
});

describe("visibleReportCategories", () => {
  it("offers every report to a full-scope member", () => {
    expect(hrefs({ grantedScopes: OWNER, anonymous: false })).toEqual(everyHref);
  });

  it("drops the reports a Viewer cannot load", () => {
    const visible = hrefs({ grantedScopes: VIEWER, anonymous: false });

    expect(visible).toContain("/reports/executive-summary");
    expect(visible).toContain("/reports/agp");
    expect(visible).toContain("/reports/comparison");
    // treatments.read
    expect(visible).not.toContain("/reports/treatments");
    expect(visible).not.toContain("/reports/day-in-review");
    expect(visible).not.toContain("/reports/idp");
    // devices.read
    expect(visible).not.toContain("/reports/battery");
    expect(visible).not.toContain("/reports/site-change-impact");
    // stepcount.read / heartrate.read / sleep.read
    expect(visible).not.toContain("/reports/steps");
    expect(visible).not.toContain("/reports/heart-rate");
    expect(visible).not.toContain("/reports/sleep");
  });

  it("offers a glucose-only share only the reports glucose alone can render", () => {
    const visible = hrefs({
      grantedScopes: GLUCOSE_ONLY_SHARE,
      anonymous: true,
    });

    expect(visible).toEqual(["/reports/readings"]);
  });

  it("still withholds member-only reports from a share holding their scopes", () => {
    const shareScopes = ["glucose.read", "treatments.read", "reports.read"];

    expect(hrefs({ grantedScopes: shareScopes, anonymous: false })).toContain("/reports/idp");
    expect(hrefs({ grantedScopes: shareScopes, anonymous: true })).not.toContain("/reports/idp");
  });

  it("withholds Day in review from a viewer who may not read devices", () => {
    const scopes = ["glucose.read", "treatments.read", "reports.read"];
    const viewers = [{ anonymous: false }, { anonymous: true, share: true }];

    for (const viewer of viewers) {
      expect(hrefs({ ...viewer, grantedScopes: scopes })).not.toContain("/reports/day-in-review");
      expect(hrefs({ ...viewer, grantedScopes: [...scopes, "devices.read"] })).toContain(
        "/reports/day-in-review"
      );
    }
  });

  it("counts a readwrite grant as its read counterpart", () => {
    const visible = hrefs({
      grantedScopes: ["glucose.readwrite"],
      anonymous: false,
    });

    expect(visible).toContain("/reports/readings");
  });

  it("offers nothing when the viewer's scopes are unknown", () => {
    expect(visibleReportCategories({ grantedScopes: [], anonymous: true })).toEqual([]);
  });

  it("drops a category whose every report is filtered out", () => {
    const ids = visibleReportCategories({
      grantedScopes: GLUCOSE_ONLY_SHARE,
      anonymous: true,
    }).map((c) => c.id);

    expect(ids).not.toContain("treatment");
    expect(ids).not.toContain("lifestyle");
  });
});

describe("visibleReportSubRoutes", () => {
  const DATA_QUALITY = "/reports/data-quality";
  const below = (viewer: ReportViewer) =>
    visibleReportSubRoutes(DATA_QUALITY, viewer).map((r) => r.href.replace(`${DATA_QUALITY}/`, ""));

  it.each<[string, ReportViewer, string[]]>([
    [
      "an owner",
      { grantedScopes: OWNER, anonymous: false },
      [
        "compression-lows",
        "erroneous-readings",
        "gaps",
        "sensor-integrity",
        "cgm-comparison",
        "rejected-uploads",
      ],
    ],
    [
      "an owner limited to 24 hours",
      { grantedScopes: OWNER, anonymous: false, limitTo24Hours: true },
      ["compression-lows", "erroneous-readings", "gaps", "sensor-integrity", "cgm-comparison"],
    ],
    [
      "a member without treatments.read",
      { grantedScopes: VIEWER, anonymous: false },
      ["compression-lows", "erroneous-readings", "gaps", "sensor-integrity", "cgm-comparison"],
    ],
    [
      "a member without reports.read",
      { grantedScopes: ["glucose.read", "treatments.read"], anonymous: false },
      ["compression-lows", "erroneous-readings", "gaps"],
    ],
    [
      "a member without glucose.read",
      { grantedScopes: ["reports.read"], anonymous: false },
      ["cgm-comparison"],
    ],
    [
      "a share with glucose and reports",
      { grantedScopes: ["glucose.read", "reports.read"], anonymous: true },
      ["compression-lows", "sensor-integrity", "cgm-comparison"],
    ],
    [
      "a glucose-only share",
      { grantedScopes: ["glucose.read"], anonymous: true },
      ["compression-lows"],
    ],
    ["a viewer whose scopes are unknown", { grantedScopes: [], anonymous: false }, []],
  ])("offers %s the sub-reports it can load", (_who, viewer, expected) => {
    expect(below(viewer)).toEqual(expected);
  });

  it("lists only the pages below the report", () => {
    const all = { grantedScopes: OWNER, anonymous: false };

    expect(visibleReportSubRoutes("/reports/sleep", all).map((r) => r.title)).toEqual([
      "Sleep night report",
    ]);
    expect(visibleReportSubRoutes("/reports/data", all)).toEqual([]);
  });
});

describe("canOpenReport", () => {
  it("answers for a listed report, a sub-route and a sub-route with a parameter", () => {
    const viewer = { grantedScopes: VIEWER, anonymous: false };

    expect(canOpenReport("/reports/agp", viewer)).toBe(true);
    expect(canOpenReport("/reports/battery", viewer)).toBe(false);
    expect(canOpenReport("/reports/data-quality/cgm-comparison", viewer)).toBe(true);
    expect(canOpenReport("/reports/data-quality/rejected-uploads", viewer)).toBe(false);
    expect(canOpenReport("/reports/sleep/2026-10-01", viewer)).toBe(false);
    expect(
      canOpenReport("/reports/sleep/2026-10-01", {
        grantedScopes: ["glucose.read", "sleep.read"],
        anonymous: false,
      })
    ).toBe(true);
  });

  it("offers a member limited to 24 hours a saved custom report, and not the builder", () => {
    const member = { grantedScopes: VIEWER, anonymous: false };
    const limited = { ...member, limitTo24Hours: true };

    for (const path of ["/reports/custom/new", "/reports/custom/abc/edit"]) {
      expect(canOpenReport(path, member)).toBe(true);
      expect(canOpenReport(path, limited)).toBe(false);
      expect(canOpenReport(path, { ...member, anonymous: true })).toBe(false);
    }
    expect(canOpenReport("/reports/custom/abc", limited)).toBe(true);
  });

  it("offers no unknown page, even to an owner", () => {
    expect(canOpenReport("/reports/unknown", { grantedScopes: OWNER, anonymous: false })).toBe(
      false
    );
  });
});

describe("reportViewer", () => {
  it("reads the viewer from the page's data", () => {
    expect(
      reportViewer({ effectivePermissions: VIEWER, limitTo24Hours: true, user: { name: "Anna" } })
    ).toEqual({ grantedScopes: VIEWER, anonymous: false, limitTo24Hours: true, share: false });
  });

  it("opens no page to a shared link that is only about data the link lacks", () => {
    const opens = (href: string, effectivePermissions: string[], isShareHost: boolean) =>
      canOpenReport(href, reportViewer({ effectivePermissions, isShareHost }));

    expect(opens("/reports/basal-analysis", ["reports.read"], true)).toBe(false);
    expect(opens("/reports/basal-analysis", ["reports.read"], false)).toBe(true);
    expect(opens("/reports/data-quality/cgm-comparison", ["reports.read"], true)).toBe(false);
    expect(
      opens("/reports/data-quality/cgm-comparison", ["glucose.read", "reports.read"], true)
    ).toBe(true);
  });

  it("takes a page with no person and no grant for an anonymous viewer who holds nothing", () => {
    expect(reportViewer({ user: null })).toMatchObject({ grantedScopes: [], anonymous: true });
  });
});

describe("getSidebarReportItems", () => {
  it("lists only available reports the viewer can load", () => {
    const items = getSidebarReportItems({
      grantedScopes: VIEWER,
      anonymous: false,
    });

    expect(items.map((i) => i.href)).not.toContain("/reports/steps");
    expect(items.map((i) => i.href)).toContain("/reports/hourly-stats");
    expect(items.map((i) => i.title)).toContain("AGP");
  });

  it("leaves a coming-soon report out even when the viewer holds its scopes", () => {
    const items = getSidebarReportItems({
      grantedScopes: [...VIEWER, "treatments.read", "food.read"],
      anonymous: false,
    });

    expect(items.map((i) => i.href)).not.toContain("/reports/meals");
  });
});

describe("a report made of several pages", () => {
  const loop = () => reportCategories().find((c) => c.id === "loop")!;

  it("is one sidebar entry at the report's address", () => {
    const items = getSidebarReportItems({ grantedScopes: OWNER, anonymous: false });
    const entries = items.filter((i) => i.href.startsWith("/reports/loop-analysis"));
    expect(entries).toEqual([
      expect.objectContaining({ title: "Loop analysis", href: "/reports/loop-analysis" }),
    ]);
  });

  it("names each page with the report", () => {
    const category = loop();
    expect(category.reports.map((r) => reportTitle(category, r))).toContain(
      "Loop analysis: Daily profile"
    );
  });

  it("is found by searching for the report", () => {
    expect(loop().reports.find((r) => r.href.endsWith("/daily-profile"))?.keywords).toContain(
      "loop analysis"
    );
  });
});

describe("report search keywords", () => {
  const find = (translated: Parameters<typeof reportKeywords>[1], word: string) =>
    Object.keys(reportKeywordWords()).filter((key) =>
      reportKeywords(key as ReportKeywordKey, translated).includes(word)
    );

  it("finds a report by a translated word and still by the English one", () => {
    const translated = {
      executiveSummary: ["Uebersicht", "Kurzbericht"],
      basalAnalysis: ["Basalrate"],
    };
    expect(find(translated, "Uebersicht")).toEqual(["executiveSummary"]);
    expect(find(translated, "Basalrate")).toEqual(["basalAnalysis"]);
    expect(find(translated, "overview")).toEqual(["executiveSummary"]);
    expect(find(translated, "background insulin")).toEqual(["basalAnalysis"]);
  });

  it("hands a report's translated and English words to search", () => {
    const german = {
      executiveSummary: ["Uebersicht", "Kurzbericht"],
      basalAnalysis: ["Basalrate"],
    };
    const keywordsOf = (href: string) =>
      reportCategories(german)
        .flatMap((c) => c.reports)
        .find((r) => r.href === href)?.keywords;

    expect(keywordsOf("/reports/executive-summary")).toEqual(
      expect.arrayContaining(["Uebersicht", "Kurzbericht", "overview"])
    );
    expect(keywordsOf("/reports/basal-analysis")).toEqual(
      expect.arrayContaining(["Basalrate", "background insulin"])
    );
    expect(keywordsOf("/reports/basal-analysis")).not.toContain("Uebersicht");
  });

  it("keeps an English word a translated list leaves out", () => {
    expect(find({}, "blood sugar")).toEqual(["readings"]);
    expect(reportKeywordWords().readings).not.toContain("blood sugar");
  });

  it("keeps an English word for every translated one", () => {
    for (const [key, words] of Object.entries(reportKeywordWords())) {
      expect(reportKeywords(key as ReportKeywordKey, {})).toEqual(
        expect.arrayContaining(words.map((word) => word.toLowerCase()))
      );
    }
  });

  it("lists a word once when the translation repeats the English", () => {
    expect(
      reportKeywords("glucoseDistribution", { glucoseDistribution: ["spread", "Verteilung"] })
    ).toEqual(["spread", "Verteilung"]);
  });

  it("gives every available report its keywords once", () => {
    for (const report of reportCategories().flatMap((c) => c.reports)) {
      if (report.status !== "available") continue;
      expect(report.keywords?.length).toBeGreaterThan(0);
      expect(new Set(report.keywords).size).toBe(report.keywords?.length);
    }
  });
});

describe("withEnglishWords", () => {
  it("puts the locale's words first, then the English ones", () => {
    expect(withEnglishWords(["Uebersicht"], ["overview", "summary"])).toEqual([
      "Uebersicht",
      "overview",
      "summary",
    ]);
  });

  it("lists a word once when both lists hold it", () => {
    expect(withEnglishWords(["spread", "Verteilung"], ["spread"])).toEqual([
      "spread",
      "Verteilung",
    ]);
  });

  it("falls back to the English words when there is no translation", () => {
    expect(withEnglishWords([], ["overview"])).toEqual(["overview"]);
  });
});

describe("reportSubRouteTitle", () => {
  it.each([
    ["/reports/data-quality/compression-lows", "Compression lows"],
    ["/reports/data-quality/erroneous-readings", "Erroneous readings"],
    ["/reports/data-quality/gaps", "Gaps and late data"],
    ["/reports/data-quality/sensor-integrity", "Signal integrity"],
    ["/reports/data-quality/cgm-comparison", "CGM comparison"],
    ["/reports/data-quality/rejected-uploads", "Rejected uploads"],
    ["/reports/sleep/2026-10-01", "Sleep night report"],
  ])("names %s", (path, name) => {
    expect(reportSubRouteTitle(path)).toBe(name);
  });

  it("has no name for an unknown path", () => {
    expect(reportSubRouteTitle("/reports/unknown")).toBeUndefined();
    expect(reportSubRouteTitle("/reports/sleep")).toBeUndefined();
  });
});

const reportPages = import.meta.glob("/src/routes/*/reports/**/+page.svelte", {
  query: "?raw",
  import: "default",
  eager: true,
}) as Record<string, string>;

const reportPathnames = Object.keys(reportPages).map((file) =>
  file
    .replace("/src/routes/(authenticated)", "")
    .replace("/+page.svelte", "")
    .replace("[date]", "2026-10-01")
);

describe("reportDescription", () => {
  it("finds the report pages on disk", () => {
    expect(reportPathnames.length).toBeGreaterThan(20);
  });

  it.each(reportPathnames)("gives %s a description", (pathname) => {
    expect(reportDescription(pathname)?.trim()).toBeTruthy();
  });

  it("is the only place a report page sets a description", () => {
    for (const source of Object.values(reportPages)) {
      expect(source).not.toMatch(/name="description"/);
    }
  });

  it("has none for a path that is not a report", () => {
    expect(reportDescription("/reports/unknown")).toBeUndefined();
  });
});

describe("withheldFromShare", () => {
  const of = (page: string, ...shared: string[]) =>
    withheldFromShare(`/reports/${page}`, [...shared, "reports.read"]);

  it("leaves a report whole that the share holds every category of", () => {
    for (const href of everyHref) {
      expect(withheldFromShare(href, OWNER)).toEqual({
        scopes: [],
        whole: false,
      });
    }
  });

  it.each([
    ["glucose-distribution", ["treatments.read"], ["glucose.read"]],
    ["hourly-stats", [], ["glucose.read"]],
    ["insulin-delivery", ["glucose.read"], ["treatments.read"]],
    ["basal-analysis", ["glucose.read"], ["treatments.read"]],
    ["site-change-impact", ["devices.read"], ["glucose.read"]],
    ["comparison", ["treatments.read"], ["glucose.read"]],
    ["comparison", [], ["glucose.read", "treatments.read"]],
    ["year-overview", [], ["glucose.read", "treatments.read"]],
    ["battery", ["glucose.read"], ["devices.read"]],
    ["sleep", ["sleep.read"], ["glucose.read"]],
    ["data-quality/sensor-integrity", ["treatments.read"], ["glucose.read"]],
  ])("withholds all of %s from a share of %j", (report, shared, scopes) => {
    expect(of(report, ...shared)).toEqual({ scopes, whole: true });
  });

  it.each([
    ["comparison", ["glucose.read"], ["treatments.read"]],
    ["year-overview", ["glucose.read"], ["treatments.read"]],
    ["year-overview", ["treatments.read"], ["glucose.read"]],
    ["day-in-review", ["glucose.read", "treatments.read"], ["devices.read"]],
  ])("names the part of %s that a share of %j does not hold", (report, shared, scopes) => {
    expect(of(report, ...shared)).toEqual({ scopes, whole: false });
  });

  it("says nothing of a page that is no report", () => {
    expect(withheldFromShare("/reports", ["food.read"])).toEqual({
      scopes: [],
      whole: false,
    });
  });

  it("leaves out nothing when the viewer's permissions could not be read", () => {
    expect(withheldFromShare("/reports/hourly-stats", [])).toEqual({ scopes: [], whole: false });
  });

  it("offers a share no report that is only about data it lacks, and a member every one", () => {
    const grantedScopes = ["glucose.read", "reports.read"];
    const shared = hrefs({ grantedScopes, anonymous: true, share: true });
    expect(shared).toContain("/reports/hourly-stats");
    expect(shared).toContain("/reports/comparison");
    expect(shared).not.toContain("/reports/insulin-delivery");
    expect(shared).not.toContain("/reports/basal-analysis");
    expect(hrefs({ grantedScopes, anonymous: false })).toContain("/reports/insulin-delivery");
  });

  it("knows the categories of every report offered to a share", () => {
    const offered = visibleReportCategories({ grantedScopes: OWNER, anonymous: true })
      .flatMap((c) => c.reports)
      .filter((r) => r.status === "available");
    // The treatment log marks each list by itself.
    expect(offered.filter((r) => !r.needs && !r.uses).map((r) => r.href)).toEqual([
      "/reports/treatments",
    ]);
  });
});
