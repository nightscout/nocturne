import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { page as pageState } from "$app/state";
import { remoteCommand } from "#lib/test-stubs/remote-resource.js";
import type { TeamDetail } from "@nocturne/api-client";

const mocks = vi.hoisted(() => ({
  renameTeam: vi.fn(),
  deleteTeam: vi.fn(),
  removeManager: vi.fn(),
  removeStaff: vi.fn(),
  goto: vi.fn(),
}));

vi.mock("#lib/api/generated/teams.generated.remote.js", () => ({
  renameTeam: (arg: unknown) => remoteCommand(mocks.renameTeam)(arg),
  deleteTeam: (arg: unknown) => remoteCommand(mocks.deleteTeam)(arg),
  removeManager: (arg: unknown) => remoteCommand(mocks.removeManager)(arg),
  removeStaff: (arg: unknown) => remoteCommand(mocks.removeStaff)(arg),
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto: (...args: unknown[]) => mocks.goto(...args),
}));

import TeamHeader from "./TeamHeader.svelte";

const teamId = "11111111-1111-1111-1111-111111111111";
const me = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";

const managerTeam: TeamDetail = {
  id: teamId,
  name: "Clinic",
  callerKind: "manager",
  managers: [
    { subjectId: me, displayName: "Alex" },
    { subjectId: "kim", displayName: "Kim" },
  ],
  staff: [{ subjectId: "jo", displayName: "Jo", hasEnded: false }],
  sites: [{ tenantId: "t1", displayName: "Sam", hasEnded: false }],
  invites: [{ id: "i1" }],
  staffInvites: [],
  accessLinks: [],
  isLastManager: false,
  canDelete: false,
};

const staffTeam: TeamDetail = {
  id: teamId,
  name: "Clinic",
  callerKind: "staff",
  managerNames: ["Alex"],
  ownStaff: { hasEnded: false, narrowing: { limitTo24Hours: false } },
};

const onInvite = vi.fn();
const onLeaving = vi.fn();
const props = (team: TeamDetail) => ({ teamId, team, onInvite, onLeaving });

const openMenu = () => page.getByRole("button", { name: "More actions for the team" }).click();
const menuItem = (name: string | RegExp) => page.getByRole("menuitem", { name });

describe("TeamHeader", () => {
  beforeEach(() => {
    pageState.data = { user: { subjectId: me } };
    for (const mock of Object.values(mocks)) mock.mockReset();
    onInvite.mockReset();
    onLeaving.mockReset();
  });

  it("states the team's facts and opens the invite for a manager", async () => {
    await render(TeamHeader, props(managerTeam));

    await expect
      .element(page.getByTestId("team-facts"))
      .toMatchTextContent("2 managers · 1 staff member · 1 person · 1 link waits");
    await page.getByTestId("team-invite").click();
    expect(onInvite).toHaveBeenCalledOnce();
  });

  it("renames the team in place on change", async () => {
    mocks.renameTeam.mockResolvedValue(undefined);
    await render(TeamHeader, props(managerTeam));

    const name = page.getByLabelText("Team name");
    await name.fill("  Camp clinic ");
    await userEvent.tab();

    await vi.waitFor(() =>
      expect(mocks.renameTeam).toHaveBeenCalledWith({ teamId, request: { name: "Camp clinic" } })
    );
  });

  it("does not rename to an empty name", async () => {
    await render(TeamHeader, props(managerTeam));

    await page.getByLabelText("Team name").fill("   ");
    await userEvent.tab();

    expect(mocks.renameTeam).not.toHaveBeenCalled();
    await expect.element(page.getByLabelText("Team name")).toHaveValue("Clinic");
  });

  it("shows the name as a heading, with no invite, to staff", async () => {
    await render(TeamHeader, props(staffTeam));

    await expect.element(page.getByRole("heading", { name: "Clinic", level: 1 })).toBeVisible();
    await expect
      .element(page.getByTestId("team-facts"))
      .toMatchTextContent("You are staff of this team.");
    expect(page.getByTestId("team-invite").elements()).toHaveLength(0);
  });

  it("offers the flag rules", async () => {
    await render(TeamHeader, props(managerTeam));
    await openMenu();
    await expect.element(menuItem("Flag rules")).toBeVisible();
  });

  it("will not let the last manager leave, and says why", async () => {
    await render(TeamHeader, props({ ...managerTeam, isLastManager: true }));

    await openMenu();
    const leave = menuItem(/Leave team/);
    await expect.element(leave).toHaveAttribute("aria-disabled", "true");
    await expect
      .element(leave)
      .toMatchTextContent("A team must keep one manager. Invite another manager before you leave.");
  });

  it("will not let the demo's staff persona leave, and says why", async () => {
    pageState.data = {
      user: { subjectId: me },
      refusedAsDemoSubject: true,
      refusedStaffWritesAsDemoSubject: false,
      demoPersona: "clinic",
    };
    await render(TeamHeader, props(staffTeam));

    await openMenu();
    const leave = menuItem(/Leave team/);
    await expect.element(leave).toHaveAttribute("aria-disabled", "true");
    await expect.element(leave).toMatchTextContent("You cannot leave a team in the demo.");
  });

  it("lets a manager leave after the confirmation", async () => {
    mocks.removeManager.mockResolvedValue(undefined);
    await render(TeamHeader, props(managerTeam));

    await openMenu();
    await menuItem(/Leave team/).click();
    await page.getByRole("alertdialog").getByRole("button", { name: "Leave team" }).click();

    await vi.waitFor(() =>
      expect(mocks.removeManager).toHaveBeenCalledWith({ teamId, subjectId: me })
    );
    expect(onLeaving).toHaveBeenCalledWith(true);
    await vi.waitFor(() => expect(mocks.goto).toHaveBeenCalledWith("/settings/teams"));
  });

  it("lets staff leave through the staff command", async () => {
    mocks.removeStaff.mockResolvedValue(undefined);
    await render(TeamHeader, props(staffTeam));

    await openMenu();
    await menuItem(/Leave team/).click();
    await page.getByRole("alertdialog").getByRole("button", { name: "Leave team" }).click();

    await vi.waitFor(() =>
      expect(mocks.removeStaff).toHaveBeenCalledWith({ teamId, subjectId: me })
    );
  });

  it("offers delete only when the API allows it", async () => {
    const first = await render(TeamHeader, props(managerTeam));
    await openMenu();
    await expect.element(menuItem(/Leave team/)).toBeVisible();
    expect(menuItem("Delete team").elements()).toHaveLength(0);
    await userEvent.keyboard("{Escape}");
    await first.unmount();

    mocks.deleteTeam.mockResolvedValue(undefined);
    await render(TeamHeader, props({ ...managerTeam, canDelete: true }));
    await openMenu();
    await menuItem("Delete team").click();
    await page.getByRole("alertdialog").getByRole("button", { name: "Delete team" }).click();

    await vi.waitFor(() => expect(mocks.deleteTeam).toHaveBeenCalledWith(teamId));
    await vi.waitFor(() => expect(mocks.goto).toHaveBeenCalledWith("/settings/teams"));
  });
});
