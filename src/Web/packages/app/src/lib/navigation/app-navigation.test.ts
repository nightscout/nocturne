import { describe, expect, it } from "vitest";
import {
  buildAppNavigation,
  readOnlyNav,
  type NavItem,
  type NavViewer,
} from "./app-navigation.svelte";

const MEMBER: NavViewer = {
  user: { subjectId: "s1" },
  isGuestSession: false,
  isPlatformAdmin: false,
  grantedScopes: ["*"],
  tenantCount: 1,
  tenantless: false,
};
/** A share link on its default categories. */
const GLUCOSE_ONLY_SHARE: NavViewer = {
  ...MEMBER,
  user: null,
  grantedScopes: ["glucose.read"],
};
const REPORTING_SHARE: NavViewer = {
  ...GLUCOSE_ONLY_SHARE,
  grantedScopes: ["glucose.read", "reports.read"],
};
const GUEST: NavViewer = {
  ...MEMBER,
  isGuestSession: true,
  grantedScopes: ["glucose.read", "reports.read"],
};

/** Surfaces only the data owner can act on. */
const OWNER_ONLY = [
  "Food",
  "Meals",
  "Notes",
  "Tools",
  "Alerts",
  "Trackers",
  "Community",
  "Legacy",
  "My settings",
  "Site settings",
];

function titles(viewer: NavViewer): string[] {
  return buildAppNavigation(viewer).map((item) => item.title);
}

describe("buildAppNavigation", () => {
  it("gives a member every surface", () => {
    const visible = titles(MEMBER);

    for (const owned of OWNER_ONLY) {
      expect(visible).toContain(owned);
    }
    expect(visible).toContain("Dashboard");
    expect(visible).toContain("Reports");
  });

  it("offers a public share only the dashboard when it grants no reports", () => {
    expect(titles(GLUCOSE_ONLY_SHARE)).toEqual(["Dashboard"]);
  });

  it("adds the calendar and reports to a public share of glucose and reports", () => {
    expect(titles(REPORTING_SHARE)).toEqual(["Dashboard", "Calendar", "Reports"]);
    expect(buildAppNavigation(REPORTING_SHARE)[1]!.href).toBe("/calendar");
  });

  it("offers a public share no calendar without glucose", () => {
    const share = { ...REPORTING_SHARE, grantedScopes: ["treatments.read", "reports.read"] };

    expect(titles(share)).toEqual(["Dashboard", "Reports"]);
  });

  it("offers a public share of the last 24 hours no calendar, and a member or guest theirs", () => {
    expect(titles({ ...REPORTING_SHARE, limitTo24Hours: true })).toEqual(["Dashboard", "Reports"]);
    expect(titles({ ...MEMBER, limitTo24Hours: true })).toContain("Calendar");
    expect(titles({ ...GUEST, limitTo24Hours: true })).toContain("Calendar");
  });

  it("offers a member the calendar whatever they may read", () => {
    expect(titles({ ...MEMBER, grantedScopes: ["alerts.read"] })).toContain("Calendar");
  });

  it("withholds every owner surface from a public share", () => {
    const visible = titles(REPORTING_SHARE);

    for (const owned of [...OWNER_ONLY, "People", "Goals"]) {
      expect(visible).not.toContain(owned);
    }
  });

  it("offers a share nothing beyond the dashboard when its scopes are unknown", () => {
    expect(titles({ ...GLUCOSE_ONLY_SHARE, grantedScopes: [] })).toEqual(["Dashboard"]);
  });

  it("groups the timeline with the profile and patient record pages for a member", () => {
    const nav = buildAppNavigation(MEMBER);
    const therapy = nav.find((item) => item.id === "time-spans");

    expect(therapy?.title).toBe("Therapy");
    expect(therapy?.children?.map((c) => c.href)).toEqual([
      "/time-spans",
      "/settings/profile",
      "/settings/patient",
    ]);

    const site = nav.find((item) => item.id === "site-settings");
    expect(site?.children?.map((c) => c.href)).not.toContain("/settings/profile");
    expect(site?.children?.map((c) => c.href)).not.toContain("/settings/patient");
  });

  it("gives a member who cannot read therapy settings the timeline alone", () => {
    const therapy = buildAppNavigation({ ...MEMBER, grantedScopes: ["glucose.read"] }).find(
      (item) => item.id === "time-spans"
    );

    expect(therapy?.href).toBe("/time-spans");
    expect(therapy?.children).toBeUndefined();
  });

  it("keeps the guest link's read-only navigation", () => {
    expect(titles(GUEST)).toEqual(["Dashboard", "Calendar", "Therapy timeline", "Reports"]);
  });

  it("does not narrow a guest link to the share's surfaces", () => {
    expect(titles({ ...GUEST, grantedScopes: ["glucose.read"] })).toContain("Reports");
  });

  it("offers Alerts to a member holding alerts.read or alerts.readwrite", () => {
    for (const scope of ["alerts.read", "alerts.readwrite"]) {
      expect(titles({ ...MEMBER, grantedScopes: [scope] })).toContain("Alerts");
    }
  });

  it("withholds Alerts from a member holding neither alerts scope", () => {
    const viewer = titles({
      ...MEMBER,
      grantedScopes: ["glucose.read", "reports.read"],
    });

    expect(viewer).not.toContain("Alerts");
    expect(viewer).not.toContain("Trackers");
    expect(viewer).toContain("My settings");
  });

  it("withholds Reports from a member without reports.read", () => {
    const withoutReports = titles({ ...MEMBER, grantedScopes: ["glucose.read", "alerts.read"] });

    expect(withoutReports).not.toContain("Reports");
    expect(withoutReports).toContain("Dashboard");
    expect(titles({ ...MEMBER, grantedScopes: ["reports.read"] })).toContain("Reports");
  });

  it("offers Notes to a member who reads treatments, and to no share or guest link", () => {
    const grantedScopes = ["glucose.read", "reports.read", "treatments.read"];
    expect(titles({ ...MEMBER, grantedScopes })).toContain("Notes");
    expect(titles({ ...MEMBER, grantedScopes: ["glucose.read"] })).not.toContain("Notes");
    expect(titles({ ...REPORTING_SHARE, grantedScopes })).not.toContain("Notes");
    expect(titles({ ...GUEST, grantedScopes })).not.toContain("Notes");
  });

  it("offers Goals, after Reports, to a member holding reports.read, and to no one else", () => {
    const visible = titles(MEMBER);
    expect(visible.indexOf("Goals")).toBe(visible.indexOf("Reports") + 1);
    expect(buildAppNavigation(MEMBER).find((item) => item.id === "goals")?.href).toBe("/goals");

    expect(titles({ ...MEMBER, grantedScopes: ["glucose.read", "alerts.read"] })).not.toContain(
      "Goals"
    );
    expect(titles(GUEST)).not.toContain("Goals");
  });

  it("offers Wrapped, marked new, just above Goals while the year in review is open", () => {
    const open = { ...MEMBER, wrappedAvailable: true };
    const visible = titles(open);
    expect(visible.indexOf("Wrapped")).toBe(visible.indexOf("Goals") - 1);
    expect(buildAppNavigation(open).find((item) => item.id === "wrapped")).toMatchObject({
      href: "/wrapped",
      badge: "new",
    });

    expect(titles(MEMBER)).not.toContain("Wrapped");
    expect(titles({ ...open, grantedScopes: ["glucose.read"] })).not.toContain("Wrapped");
    expect(titles({ ...GUEST, wrappedAvailable: true })).not.toContain("Wrapped");
    expect(titles({ ...open, tenantless: true })).not.toContain("Wrapped");
  });

  it("offers the platform group only to a platform admin", () => {
    expect(titles(MEMBER)).not.toContain("Platform");
    expect(titles({ ...MEMBER, isPlatformAdmin: true })).toContain("Platform");
  });

  it("narrows the site group to the pages a member can use", () => {
    const site = buildAppNavigation({
      ...MEMBER,
      grantedScopes: ["glucose.read", "reports.read"],
    }).find((item) => item.id === "site-settings");

    expect(site?.children?.map((child) => child.href)).toEqual(["/settings/connectors"]);
  });

  it("keeps only the pages of the person and of the server on a tenantless host", () => {
    const settings = buildAppNavigation({
      ...MEMBER,
      isPlatformAdmin: true,
      tenantless: true,
    }).filter((item) => item.children?.some((child) => child.href.startsWith("/settings")));

    expect(settings.map((item) => item.id)).toEqual(["settings", "platform"]);
    expect(settings[0]!.children!.map((child) => child.href)).toEqual([
      "/settings/account",
      "/settings/appearance",
      "/settings/teams",
    ]);
    expect(settings[1]!.children!.map((child) => child.href)).toEqual([
      "/settings/admin",
      "/settings/admin/tenants",
      "/settings/admin/invites",
      "/settings/access-requests",
      "/settings/admin/connector-cursors",
    ]);
  });

  it("leaves Teams out of the settings for a viewer who may not read teams", () => {
    const hrefs = buildAppNavigation({ ...MEMBER, canReadTeams: false })
      .flatMap((item) => item.children ?? [])
      .map((child) => child.href);

    expect(hrefs).toContain("/settings/account");
    expect(hrefs).not.toContain("/settings/teams");
  });

  it("offers the tenant switcher only to a member holding more than one", () => {
    expect(titles({ ...MEMBER, tenantCount: 2 })).toContain("People");
    expect(titles({ ...REPORTING_SHARE, tenantCount: 2 })).not.toContain("People");
  });
});

describe("trackers, community and legacy", () => {
  function hrefs(id: NavItem["id"]): (string | undefined)[] | undefined {
    const item = buildAppNavigation(MEMBER).find((entry) => entry.id === id);
    return item?.children ? item.children.map((child) => child.href) : [item?.href];
  }

  it("puts the notification inbox beside trackers", () => {
    expect(hrefs("trackers")).toEqual(["/trackers", "/notifications"]);
  });

  it("offers the body sites to a viewer who can read devices", () => {
    expect(hrefs("body-sites")).toEqual(["/sites"]);
  });

  it("offers the community page as its own entry", () => {
    expect(hrefs("community")).toEqual(["/community"]);
  });

  it("files the Nightscout move under Legacy", () => {
    expect(hrefs("legacy")).toEqual(["/settings/migration"]);
  });
});

describe("readOnlyNav", () => {
  /** The member navigation with every title replaced, as another locale would render it. */
  function retitled(title: (item: NavItem) => string): NavItem[] {
    return buildAppNavigation(MEMBER).map((item) => ({ ...item, title: title(item) }));
  }

  const ids = (items: NavItem[] | null) => items?.map((item) => item.id);

  const RETITLINGS: [string, (item: NavItem) => string][] = [
    ["a translated title", (item) => `Traduit ${item.id}`],
    [
      "a title another entry uses in English",
      (item) => (item.id === "dashboard" ? "Settings" : "Dashboard"),
    ],
    ["an empty title", () => ""],
  ];

  it.each(RETITLINGS)("keeps a guest's entries under %s", (_, title) => {
    expect(ids(readOnlyNav(retitled(title), GUEST))).toEqual([
      "dashboard",
      "calendar",
      "time-spans",
      "reports",
    ]);
  });

  it.each(RETITLINGS)("keeps a public share's entries under %s", (_, title) => {
    expect(ids(readOnlyNav(retitled(title), GLUCOSE_ONLY_SHARE))).toEqual(["dashboard"]);
    expect(ids(readOnlyNav(retitled(title), REPORTING_SHARE))).toEqual([
      "dashboard",
      "calendar",
      "reports",
    ]);
  });
});
