import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { createQueryResource, type RemoteQueryStub } from "#lib/test-stubs/remote-resource.js";
import type { TeamPersonStaffList, TeamSiteAccess } from "@nocturne/api-client";

const mocks = vi.hoisted(() => ({
  staff: undefined as unknown as TeamPersonStaffList,
  getTeamPersonStaff: vi.fn(),
  refresh: vi.fn(),
  cache: new Map<string, unknown>(),
}));

vi.mock("#lib/api/generated/teams.generated.remote.js", () => ({
  getTeamPersonStaff: (arg: unknown) => {
    mocks.getTeamPersonStaff(arg);
    const key = JSON.stringify(arg);
    if (!mocks.cache.has(key)) {
      // Each answer re-reads mocks.staff, and the reads re-render when it lands, as a remote query does.
      const query = createQueryResource(
        async () => mocks.staff
      ) as RemoteQueryStub<TeamPersonStaffList> & {
        changed(): void;
      };
      const refresh = query.refresh.bind(query);
      query.refresh = () => {
        mocks.refresh();
        return refresh().then(() => query.changed());
      };
      void query.then(() => query.changed());
      mocks.cache.set(key, query);
    }
    return mocks.cache.get(key) as RemoteQueryStub<TeamPersonStaffList>;
  },
}));

import TeamPeopleList from "./TeamPeopleList.svelte";

const teamId = "11111111-1111-1111-1111-111111111111";

function site(overrides: Partial<TeamSiteAccess> = {}): TeamSiteAccess {
  return {
    tenantId: "t-sam",
    displayName: "Sam's site",
    roleNames: ["Viewer"],
    limitTo24Hours: false,
    givenAt: "2026-11-01T00:00:00Z",
    staffRule: "team_decides",
    pendingStaffCount: 0,
    declinedStaffCount: 0,
    hasEnded: false,
    ...overrides,
  };
}

const sam = site();
const lee = site({
  tenantId: "t-lee",
  displayName: "Lee's site",
  pendingStaffCount: 2,
  staffRule: "owner_approves",
});
const kim = site({ tenantId: "t-kim", displayName: "Kim's site", hasEnded: true });

describe("TeamPeopleList", () => {
  const onInvite = vi.fn();

  beforeEach(() => {
    onInvite.mockReset();
    mocks.getTeamPersonStaff.mockReset();
    mocks.refresh.mockReset();
    mocks.cache.clear();
    mocks.staff = { tenantId: "t-sam", displayName: "Sam's site", staff: [] };
  });

  it("offers an access link from the empty state", async () => {
    render(TeamPeopleList, { teamId, sites: [], groups: [], onInvite });

    await page.getByRole("button", { name: "Make an access link" }).click();
    expect(onInvite).toHaveBeenCalledOnce();
  });

  it("shows each person's staff rule, waiting staff and groups", async () => {
    render(TeamPeopleList, {
      teamId,
      sites: [sam, lee],
      groups: [{ id: "g1", name: "Cabin 4", people: [{ tenantId: "t-sam" }], staff: [] }],
      onInvite,
    });

    await expect
      .element(page.getByText(/The team decides which staff can see this person\./))
      .toBeVisible();
    await expect.element(page.getByText(/An owner approves each staff member\./)).toBeVisible();
    await expect.element(page.getByText(/2 staff members wait for approval\./)).toBeVisible();
    await expect.element(page.getByText("Cabin 4")).toBeVisible();
  });

  it("offers no filter when no one waits and no access ended", async () => {
    render(TeamPeopleList, { teamId, sites: [sam], groups: [], onInvite });

    await expect.element(page.getByText("Sam's site")).toBeVisible();
    expect(page.getByRole("group", { name: "Which people to show" }).elements()).toHaveLength(0);
  });

  it("filters to the people with waiting staff, and to those whose access ended", async () => {
    render(TeamPeopleList, { teamId, sites: [sam, lee, kim], groups: [], onInvite });

    await page.getByText("Waiting 1").click();
    await expect.element(page.getByText("Lee's site")).toBeVisible();
    expect(page.getByText("Sam's site").elements()).toHaveLength(0);

    await page.getByText("Ended 1").click();
    await expect.element(page.getByText("Kim's site")).toBeVisible();
    expect(page.getByText("Lee's site").elements()).toHaveLength(0);

    await page.getByText("All 3").click();
    await expect.element(page.getByText("Sam's site")).toBeVisible();
  });

  it("opens the person's staff in a panel and returns focus to the row on close", async () => {
    render(TeamPeopleList, { teamId, sites: [sam], groups: [], onInvite });

    const row = page.getByRole("button", { name: /Sam's site/ });
    await row.click();

    await expect.element(page.getByTestId("person-staff-panel")).toBeVisible();
    expect(mocks.getTeamPersonStaff).toHaveBeenCalledWith({ teamId, tenantId: "t-sam" });

    await userEvent.keyboard("{Escape}");
    await expect.element(page.getByTestId("person-staff-panel")).not.toBeInTheDocument();
    await expect.element(row).toHaveFocus();
  });
});

describe("PersonStaffPanel, opened from the list", () => {
  beforeEach(() => {
    mocks.getTeamPersonStaff.mockReset();
    mocks.refresh.mockReset();
    mocks.cache.clear();
  });

  // The panel renders its header inside a Sheet; a bare render would lose the Sheet's context.
  async function renderPanel(target: TeamSiteAccess) {
    render(TeamPeopleList, { teamId, sites: [target], groups: [], onInvite: () => {} });
    await page.getByRole("button", { name: new RegExp(target.displayName ?? "") }).click();
  }

  it("groups the staff into those who see, wait and cannot, with a reason only where the team caused it", async () => {
    mocks.staff = {
      tenantId: "t-sam",
      displayName: "Sam's site",
      staff: [
        { subjectId: "a", displayName: "Avery", state: "sees" },
        { subjectId: "b", displayName: "Blake", state: "waits" },
        { subjectId: "c", displayName: "Casey", state: "cannot", reason: "not_in_group" },
        { subjectId: "d", displayName: "Drew", state: "cannot", reason: "ended" },
        { subjectId: "e", displayName: "Emery", state: "cannot" },
      ],
    };
    await renderPanel(sam);

    const panel = page.getByTestId("person-staff-panel");
    await expect
      .element(panel.getByRole("heading", { name: "1 staff member can see this person" }))
      .toBeVisible();
    await expect
      .element(panel.getByRole("heading", { name: "1 waits for the site's approval" }))
      .toBeVisible();
    await expect
      .element(panel.getByRole("heading", { name: "3 cannot see this person" }))
      .toBeVisible();
    await expect
      .element(panel.getByRole("listitem").filter({ hasText: "Casey" }))
      .toHaveTextContent("Not in a group with this person");
    await expect
      .element(panel.getByRole("listitem").filter({ hasText: "Drew" }))
      .toHaveTextContent("Their time on the team ended");
    await expect
      .element(panel.getByRole("listitem").filter({ hasText: "Emery" }))
      .toHaveTextContent(/^\s*Emery\s*$/);
    await expect
      .element(panel.getByText("A reason shows only when the team caused it."))
      .toBeVisible();
  });

  it("leaves out the waiting and cannot groups when they are empty", async () => {
    mocks.staff = {
      tenantId: "t-sam",
      displayName: "Sam's site",
      staff: [{ subjectId: "a", displayName: "Avery", state: "sees" }],
    };
    await renderPanel(sam);

    const panel = page.getByTestId("person-staff-panel");
    await expect
      .element(panel.getByRole("heading", { name: "1 staff member can see this person" }))
      .toBeVisible();
    expect(panel.getByText(/approval/).elements()).toHaveLength(0);
    expect(panel.getByText(/cannot see this person/).elements()).toHaveLength(0);
  });

  it("says the team has no staff", async () => {
    mocks.staff = { tenantId: "t-sam", displayName: "Sam's site", staff: [] };
    await renderPanel(sam);

    await expect.element(page.getByText("This team has no staff.")).toBeVisible();
  });

  it("fetches once on the first open and refreshes the cached answer on a reopen", async () => {
    mocks.staff = {
      tenantId: "t-sam",
      displayName: "Sam's site",
      staff: [{ subjectId: "a", displayName: "Avery", state: "sees" }],
    };
    render(TeamPeopleList, { teamId, sites: [sam], groups: [], onInvite: () => {} });
    const row = page.getByRole("button", { name: /Sam's site/ });

    await row.click();
    await expect.element(page.getByText("Avery")).toBeVisible();
    expect(mocks.refresh).not.toHaveBeenCalled();

    await userEvent.keyboard("{Escape}");
    await expect.element(page.getByTestId("person-staff-panel")).not.toBeInTheDocument();

    mocks.staff = {
      tenantId: "t-sam",
      displayName: "Sam's site",
      staff: [{ subjectId: "b", displayName: "Blake", state: "cannot" }],
    };
    await row.click();
    await expect.element(page.getByText("Blake")).toBeVisible();
    expect(page.getByText("Avery").elements()).toHaveLength(0);
    expect(mocks.refresh).toHaveBeenCalledTimes(1);
  });

  it("refreshes an open panel when the tab is shown again", async () => {
    mocks.staff = {
      tenantId: "t-sam",
      displayName: "Sam's site",
      staff: [{ subjectId: "a", displayName: "Avery", state: "sees" }],
    };
    await renderPanel(sam);
    await expect.element(page.getByText("Avery")).toBeVisible();

    mocks.staff = {
      tenantId: "t-sam",
      displayName: "Sam's site",
      staff: [{ subjectId: "b", displayName: "Blake", state: "cannot" }],
    };
    Object.defineProperty(document, "hidden", { configurable: true, get: () => false });
    document.dispatchEvent(new Event("visibilitychange"));

    await expect.element(page.getByText("Blake")).toBeVisible();
  });

  it("asks the API for nothing when the team's access to the person ended", async () => {
    await renderPanel(kim);

    await expect
      .element(
        page.getByText(
          "The team's access to this person ended. No staff member sees them through the team."
        )
      )
      .toBeVisible();
    expect(mocks.getTeamPersonStaff).not.toHaveBeenCalled();
  });
});
