import { describe, expect, it } from "vitest";
import {
  settingsGroups,
  visibleSettingsGroups,
  type SettingsViewer,
} from "./settings-navigation.svelte";

const OWNER: SettingsViewer = { grantedScopes: ["*"], isPlatformAdmin: false };

function hrefs(viewer: SettingsViewer): Record<string, string[]> {
  return Object.fromEntries(
    visibleSettingsGroups(viewer).map((group) => [group.id, group.links.map((l) => l.href)])
  );
}

describe("visibleSettingsGroups", () => {
  it("gives an owner the personal and site groups, without the platform group", () => {
    const groups = hrefs(OWNER);

    expect(Object.keys(groups)).toEqual(["personal", "site"]);
    expect(groups.site).toContain("/setup");
    expect(groups.site).toContain("/settings/site");
    expect(groups.site).toContain("/settings/audit");
  });

  it("offers Teams in the personal group, to a viewer who holds no site scope", () => {
    expect(hrefs({ grantedScopes: [], isPlatformAdmin: false }).personal).toContain(
      "/settings/teams"
    );
    expect(hrefs(OWNER).site).not.toContain("/settings/teams");
  });

  it("does not offer Teams to a viewer who may not read teams", () => {
    expect(
      hrefs({ grantedScopes: [], isPlatformAdmin: false, canReadTeams: false }).personal
    ).not.toContain("/settings/teams");
  });

  it("adds the platform group for a platform admin", () => {
    expect(hrefs({ ...OWNER, isPlatformAdmin: true }).platform).toEqual([
      "/settings/admin",
      "/settings/admin/tenants",
      "/settings/admin/invites",
      "/settings/access-requests",
      "/settings/admin/connector-cursors",
    ]);
  });

  it("offers a platform admin who holds no site scope the platform group still", () => {
    expect(Object.keys(hrefs({ grantedScopes: [], isPlatformAdmin: true }))).toContain("platform");
  });

  it("offers each site page only to a member holding one of its scopes", () => {
    const groups = hrefs({
      grantedScopes: ["therapy.read", "members.invite"],
      isPlatformAdmin: false,
    });

    expect(groups.site).toEqual([
      "/settings/patient",
      "/settings/profile",
      "/settings/connectors",
      "/settings/members",
    ]);
  });

  it("satisfies a read scope with its readwrite counterpart", () => {
    expect(hrefs({ grantedScopes: ["therapy.readwrite"], isPlatformAdmin: false }).site).toEqual([
      "/settings/patient",
      "/settings/profile",
      "/settings/connectors",
    ]);
  });

  it("offers every member Connectors & apps, where their own apps and API keys are", () => {
    expect(hrefs({ grantedScopes: ["glucose.read"], isPlatformAdmin: false }).site).toEqual([
      "/settings/connectors",
    ]);
  });

  it("drops a group left with no links", () => {
    expect(Object.keys(hrefs({ grantedScopes: [], isPlatformAdmin: false }))).not.toContain(
      "platform"
    );
  });

  it("does not offer the help pages as settings", () => {
    const all = Object.values(hrefs({ ...OWNER, isPlatformAdmin: true })).flat();

    expect(all).not.toContain("/settings/support");
    expect(all).not.toContain("/community");
  });
});

describe("the scope of each link", () => {
  const links = settingsGroups().flatMap((group) =>
    group.links.map((link) => ({ group: group.id, href: link.href, pageScope: link.pageScope }))
  );

  it.each(links)("$href has one", ({ pageScope }) => {
    expect(["person", "site", "server"]).toContain(pageScope);
  });

  it("is the server for the platform group alone, and the site for every site setting", () => {
    for (const { group, href, pageScope } of links) {
      expect(pageScope === "server", href).toBe(group === "platform");
      if (group === "site") expect(pageScope, href).toBe("site");
    }
  });
});

describe("visibleSettingsGroups on a tenantless host", () => {
  it("gives a person the personal pages that belong to no site, and no other group", () => {
    expect(hrefs({ ...OWNER, tenantless: true })).toEqual({
      personal: ["/settings/account", "/settings/appearance", "/settings/teams"],
    });
  });

  it("gives a platform admin the whole platform group", () => {
    const admin: SettingsViewer = { grantedScopes: [], isPlatformAdmin: true };

    expect(hrefs({ ...admin, tenantless: true }).platform).toEqual(hrefs(admin).platform);
  });
});
