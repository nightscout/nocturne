import { describe, expect, it } from "vitest";
import { filterTenantlessNav, isTenantlessRoute } from "./tenantless-navigation";

describe("filterTenantlessNav", () => {
  it("keeps the cross-tenant dashboard and drops tenant-scoped pages", () => {
    const items = [
      { title: "Dashboard", href: "/" },
      { title: "Calendar", href: "/calendar" },
      { title: "Clock", href: "/clock" },
      { title: "People", href: "/people" },
    ];

    expect(filterTenantlessNav(items)).toEqual([{ title: "Dashboard", href: "/" }]);
  });

  it("keeps only the subject-scoped pages in the settings group", () => {
    const items = [
      {
        title: "Settings",
        children: [
          { title: "Setup", href: "/setup" },
          { title: "Account", href: "/settings/account" },
          { title: "Therapy", href: "/settings/profile" },
          { title: "Appearance", href: "/settings/appearance" },
          { title: "Sharing & privacy", href: "/settings/members" },
        ],
      },
    ];

    expect(filterTenantlessNav(items)).toEqual([
      {
        title: "Settings",
        children: [
          { title: "Account", href: "/settings/account" },
          { title: "Appearance", href: "/settings/appearance" },
        ],
      },
    ]);
  });

  it("admits the subject's own settings pages as routes", () => {
    expect(isTenantlessRoute("/settings/appearance")).toBe(true);
    expect(isTenantlessRoute("/settings/account")).toBe(true);
  });

  it("admits the teams pages, which belong to the person, as routes", () => {
    expect(isTenantlessRoute("/settings/teams")).toBe(true);
    expect(isTenantlessRoute("/settings/teams/0d3c1f52-7a4b-4f4e-9d1a-1c2b3d4e5f60")).toBe(true);
    expect(isTenantlessRoute("/teams/join")).toBe(true);
    expect(isTenantlessRoute("/teams/join-staff")).toBe(true);
    expect(isTenantlessRoute("/teams/access")).toBe(true);
    expect(isTenantlessRoute("/people/rules")).toBe(true);
    const team = "/people/teams/0d3c1f52-7a4b-4f4e-9d1a-1c2b3d4e5f60";
    for (const href of [team, `${team}/people`, `${team}/groups`, `${team}/groups/1a2b`]) {
      expect(isTenantlessRoute(href)).toBe(true);
    }
  });

  it("does not admit paths that only resemble the teams pages", () => {
    for (const href of [
      "/settings/teams/a/b",
      "/settings/teams/",
      "/teams",
      "/teams/join/x",
      "/teams/join-staff/x",
      "/teams/access/x",
      "/teams/accessx",
      "/teams/access/",
      "/people",
      "/people/teams",
      "/people/teams/a/wall",
      "/people/teams/a/groups/b/c",
      "/people/teams/a/people/b",
    ]) {
      expect(isTenantlessRoute(href)).toBe(false);
    }
  });

  it("keeps the pages of a site off a tenantless host", () => {
    for (const href of [
      "/setup",
      "/settings/members",
      "/settings/profile",
      "/settings/site",
      "/settings/notifications",
      "/settings/integrations/chat",
      "/settings/support",
      "/settings/grants",
      "/community",
      "/trackers",
    ]) {
      expect(isTenantlessRoute(href), href).toBe(false);
    }
  });

  it("admits the settings index and every server page", () => {
    for (const href of [
      "/settings",
      "/settings/admin",
      "/settings/admin/tenants",
      "/settings/admin/invites",
      "/settings/admin/connector-cursors",
      "/settings/access-requests",
    ]) {
      expect(isTenantlessRoute(href), href).toBe(true);
    }
  });

  it("drops a group whose children are all tenant-scoped, leaving no empty heading", () => {
    const items = [
      {
        title: "Alerts",
        children: [
          { title: "Rules", href: "/alerts" },
          { title: "History", href: "/alerts/history" },
        ],
      },
    ];

    expect(filterTenantlessNav(items)).toEqual([]);
  });

  it("does not mutate the input", () => {
    const items = [{ title: "Settings", children: [{ title: "Setup", href: "/setup" }] }];

    filterTenantlessNav(items);

    expect(items[0]!.children).toHaveLength(1);
  });

  it("drops an item that carries neither an href nor children", () => {
    const items = [{ title: "Separator", href: undefined }];

    expect(filterTenantlessNav(items)).toEqual([]);
  });
});

describe("isTenantlessRoute", () => {
  it("rejects tenant-scoped routes", () => {
    expect(isTenantlessRoute("/calendar")).toBe(false);
    expect(isTenantlessRoute("/people")).toBe(false);
    expect(isTenantlessRoute("/settings/members")).toBe(false);
  });

  it("matches whole paths, not prefixes", () => {
    // "/" must not admit every path.
    expect(isTenantlessRoute("/reports")).toBe(false);
  });
});
