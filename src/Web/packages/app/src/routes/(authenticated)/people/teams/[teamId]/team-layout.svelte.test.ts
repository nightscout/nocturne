import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { page as pageState } from "$app/state";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import type { TeamDetail } from "@nocturne/api-client";

const mocks = vi.hoisted(() => ({
  team: undefined as unknown as TeamDetail,
  getTeam: vi.fn(),
}));

vi.mock("#lib/api/generated/teams.generated.remote.js", () => ({
  getTeam: (id: string) => {
    mocks.getTeam(id);
    return remoteQuery(() => mocks.team);
  },
  getTeamPersonStaff: vi.fn(),
  renameTeam: vi.fn(),
  deleteTeam: vi.fn(),
  removeManager: vi.fn(),
  removeStaff: vi.fn(),
  updateStaff: vi.fn(),
  setStaffReach: vi.fn(),
  createStaffInvite: vi.fn(),
  createManagerInvite: vi.fn(),
  createAccessLink: vi.fn(),
  revokeStaffInvite: vi.fn(),
  revokeManagerInvite: vi.fn(),
  revokeAccessLink: vi.fn(),
  createGroup: vi.fn(),
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto: vi.fn(),
}));

import TeamLayoutHarness from "./TeamLayoutHarness.test.svelte";

const teamId = "11111111-1111-1111-1111-111111111111";
const me = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";

const managerTeam: TeamDetail = {
  id: teamId,
  name: "Clinic",
  callerKind: "manager",
  managers: [{ subjectId: me, displayName: "Alex" }],
  managerNames: ["Alex"],
  staff: [],
  sites: [],
  groups: [],
  invites: [],
  staffInvites: [],
  accessLinks: [],
  suggestableRoles: [{ slug: "viewer", name: "Viewer", permissions: ["glucose.read"] }],
  staffReach: "every_person",
  isLastManager: true,
  canDelete: false,
};

const staffTeam: TeamDetail = {
  id: teamId,
  name: "Clinic",
  callerKind: "staff",
  managerNames: ["Alex", "Kim"],
  ownStaff: {
    hasEnded: false,
    narrowing: { roleCeilingSlug: "viewer", limitTo24Hours: true },
    sitesBlocked: 0,
  },
  suggestableRoles: [{ slug: "viewer", name: "Viewer", permissions: ["glucose.read"] }],
};

describe("team layout", () => {
  beforeEach(() => {
    pageState.params = { teamId };
    pageState.route = { id: "/(authenticated)/people/teams/[teamId]" };
    pageState.data = { user: { subjectId: me } };
    mocks.team = managerTeam;
    mocks.getTeam.mockReset();
  });

  it("shows the tabs to a manager, with the tab in view marked", async () => {
    await render(TeamLayoutHarness);

    const tabs = page.getByRole("navigation", { name: "Team" });
    await expect.element(tabs).toBeVisible();
    await expect
      .element(tabs.getByRole("link", { name: /Staff/ }))
      .toHaveAttribute("aria-current", "page");
    await expect
      .element(tabs.getByRole("link", { name: /People/ }))
      .toHaveAttribute("href", `/people/teams/${teamId}/people`);
    expect(mocks.getTeam).toHaveBeenCalledWith(teamId);
  });

  it("marks the groups tab on a group's own page", async () => {
    pageState.route = { id: "/(authenticated)/people/teams/[teamId]/groups/[groupId]" };
    await render(TeamLayoutHarness, { tab: "groups" });

    await expect
      .element(page.getByRole("navigation", { name: "Team" }).getByRole("link", { name: /Groups/ }))
      .toHaveAttribute("aria-current", "page");
  });

  it("leads back to People, or to the list of teams on a host with no tenant", async () => {
    const first = await render(TeamLayoutHarness);
    await expect
      .element(page.getByRole("link", { name: "People", exact: true }))
      .toHaveAttribute("href", "/people");
    await first.unmount();

    pageState.data = { user: { subjectId: me }, tenantless: true };
    await render(TeamLayoutHarness);
    await expect
      .element(page.getByRole("link", { name: "Teams", exact: true }))
      .toHaveAttribute("href", "/settings/teams");
  });

  it("opens the invite on the choice of kind from the header", async () => {
    await render(TeamLayoutHarness);

    await page.getByTestId("team-invite").click();

    await expect.element(page.getByRole("heading", { name: "Invite" })).toBeVisible();
  });

  it("opens a staff link straight away from the empty staff list", async () => {
    await render(TeamLayoutHarness);

    await page.getByRole("button", { name: "Invite a staff member" }).click();

    await expect.element(page.getByRole("heading", { name: "Make a staff link" })).toBeVisible();
  });

  it("opens an access link straight away from the empty people list", async () => {
    pageState.route = { id: "/(authenticated)/people/teams/[teamId]/people" };
    await render(TeamLayoutHarness, { tab: "people" });

    await page.getByRole("button", { name: "Make an access link" }).click();

    await expect.element(page.getByRole("heading", { name: "Make an access link" })).toBeVisible();
  });

  it("shows staff their own access and the managers' names, with no tabs and no invite", async () => {
    mocks.team = staffTeam;
    await render(TeamLayoutHarness);

    await expect.element(page.getByRole("heading", { name: "Your access" })).toBeVisible();
    await expect.element(page.getByText(/No more than the role Viewer/)).toBeVisible();
    await expect.element(page.getByText("Kim")).toBeVisible();
    expect(page.getByRole("navigation", { name: "Team" }).elements()).toHaveLength(0);
    expect(page.getByTestId("team-invite").elements()).toHaveLength(0);
  });

  it("tells staff that a manager's tab is for managers only", async () => {
    mocks.team = staffTeam;
    await render(TeamLayoutHarness, { tab: "groups" });

    await expect
      .element(page.getByText(/Only a manager of the team can see this page\./))
      .toBeVisible();
    await expect
      .element(page.getByRole("link", { name: "Go to your access" }))
      .toHaveAttribute("href", `/people/teams/${teamId}`);
  });

  it("shows one sentence, and asks the API for nothing, for the demo visitor", async () => {
    pageState.data = { refusedAsDemoSubject: true };
    await render(TeamLayoutHarness);

    await expect.element(page.getByText("Teams are not available in the demo.")).toBeVisible();
    expect(mocks.getTeam).not.toHaveBeenCalled();
  });
});
