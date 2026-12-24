import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { remoteCommand } from "#lib/test-stubs/remote-resource.js";
import type { TeamGroup, TeamSiteAccess, TeamStaffMember } from "@nocturne/api-client";

const mocks = vi.hoisted(() => ({
  createGroup: vi.fn(),
  renameGroup: vi.fn(),
  deleteGroup: vi.fn(),
  addGroupMembers: vi.fn(),
  removeGroupPerson: vi.fn(),
  removeGroupStaff: vi.fn(),
  goto: vi.fn(),
}));

vi.mock("#lib/api/generated/teams.generated.remote.js", () => ({
  createGroup: (arg: unknown) => remoteCommand(mocks.createGroup)(arg),
  renameGroup: (arg: unknown) => remoteCommand(mocks.renameGroup)(arg),
  deleteGroup: (arg: unknown) => remoteCommand(mocks.deleteGroup)(arg),
  addGroupMembers: (arg: unknown) => remoteCommand(mocks.addGroupMembers)(arg),
  removeGroupPerson: (arg: unknown) => remoteCommand(mocks.removeGroupPerson)(arg),
  removeGroupStaff: (arg: unknown) => remoteCommand(mocks.removeGroupStaff)(arg),
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
  goto: (...args: unknown[]) => mocks.goto(...args),
}));

import TeamGroupsList from "./TeamGroupsList.svelte";
import TeamGroupDetail from "./TeamGroupDetail.svelte";

const teamId = "11111111-1111-1111-1111-111111111111";

const site = (tenantId: string, displayName: string, hasEnded = false): TeamSiteAccess => ({
  tenantId,
  displayName,
  roleNames: ["Viewer"],
  limitTo24Hours: false,
  givenAt: "2026-11-01T00:00:00Z",
  hasEnded,
});
const member = (subjectId: string, displayName: string, hasEnded = false): TeamStaffMember => ({
  subjectId,
  displayName,
  narrowing: { limitTo24Hours: false },
  hasEnded,
});

const cabin: TeamGroup = {
  id: "g1",
  name: "Cabin 4",
  people: [{ tenantId: "t-sam", displayName: "Sam's site" }],
  staff: [{ subjectId: "jo", displayName: "Jo" }],
};

beforeEach(() => {
  for (const mock of Object.values(mocks)) mock.mockReset();
});

describe("TeamGroupsList", () => {
  it("offers a new group from the empty state and opens it once added", async () => {
    mocks.createGroup.mockResolvedValue({ id: "g9" });
    await render(TeamGroupsList, { teamId, groups: [] });

    await page.getByRole("button", { name: "New group" }).click();
    await expect.element(page.getByLabelText("Group name")).toHaveFocus();
    await page.getByLabelText("Group name").fill("  Cabin 5 ");
    await page.getByRole("button", { name: "Add group" }).click();

    await vi.waitFor(() =>
      expect(mocks.createGroup).toHaveBeenCalledWith({ teamId, request: { name: "Cabin 5" } })
    );
    await vi.waitFor(() =>
      expect(mocks.goto).toHaveBeenCalledWith(`/people/teams/${teamId}/groups/g9`)
    );
  });

  it("lists each group as a link with its counts", async () => {
    await render(TeamGroupsList, { teamId, groups: [cabin] });

    const link = page.getByRole("link", { name: /Cabin 4/ });
    await expect.element(link).toHaveAttribute("href", `/people/teams/${teamId}/groups/g1`);
    await expect.element(link).toMatchTextContent("1 person · 1 staff member");
  });

  it("keeps the form open with the reason when adding fails", async () => {
    mocks.createGroup.mockRejectedValue({ status: 500, body: {} });
    await render(TeamGroupsList, { teamId, groups: [cabin] });

    await page.getByRole("button", { name: "New group" }).click();
    await page.getByLabelText("Group name").fill("Cabin 5");
    await page.getByRole("button", { name: "Add group" }).click();

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("Could not add the group. Try again.");
    expect(mocks.goto).not.toHaveBeenCalled();
  });
});

describe("TeamGroupDetail", () => {
  const props = (overrides: Record<string, unknown> = {}) => ({
    teamId,
    group: cabin,
    sites: [
      site("t-sam", "Sam's site"),
      site("t-lee", "Lee's site"),
      site("t-kim", "Kim's site"),
      site("t-old", "Old site", true),
    ],
    staff: [member("jo", "Jo"), member("rae", "Rae")],
    narrowsToGroups: true,
    ...overrides,
  });

  it("renames the group in place", async () => {
    mocks.renameGroup.mockResolvedValue(undefined);
    await render(TeamGroupDetail, props());

    await page.getByRole("button", { name: "Rename" }).click();
    await page.getByLabelText("Group name").fill("Cabin Four");
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() =>
      expect(mocks.renameGroup).toHaveBeenCalledWith({
        teamId,
        groupId: "g1",
        request: { name: "Cabin Four" },
      })
    );
  });

  it("removes the group after the confirmation and goes back to the groups", async () => {
    mocks.deleteGroup.mockResolvedValue(undefined);
    await render(TeamGroupDetail, props());

    await page.getByRole("button", { name: "Remove group" }).click();
    const dialog = page.getByRole("alertdialog");
    await expect
      .element(dialog)
      .toMatchTextContent("Its staff stop seeing its people through the team");
    await dialog.getByRole("button", { name: "Remove group" }).click();

    await vi.waitFor(() =>
      expect(mocks.deleteGroup).toHaveBeenCalledWith({ teamId, groupId: "g1" })
    );
    await vi.waitFor(() =>
      expect(mocks.goto).toHaveBeenCalledWith(`/people/teams/${teamId}/groups`)
    );
  });

  it("removes a person and a staff member from the group", async () => {
    mocks.removeGroupPerson.mockResolvedValue(undefined);
    mocks.removeGroupStaff.mockResolvedValue(undefined);
    await render(TeamGroupDetail, props());

    await page.getByRole("button", { name: "Remove Sam's site from Cabin 4" }).click();
    await vi.waitFor(() =>
      expect(mocks.removeGroupPerson).toHaveBeenCalledWith({
        teamId,
        groupId: "g1",
        tenantId: "t-sam",
      })
    );
    await page.getByRole("button", { name: "Remove Jo from Cabin 4" }).click();
    await vi.waitFor(() =>
      expect(mocks.removeGroupStaff).toHaveBeenCalledWith({
        teamId,
        groupId: "g1",
        subjectId: "jo",
      })
    );
  });

  it("offers only current people who are not in the group yet, and adds the chosen ones in one change", async () => {
    mocks.addGroupMembers.mockResolvedValue(undefined);
    await render(TeamGroupDetail, props());

    await page.getByRole("button", { name: "Add people" }).click();
    const dialog = page.getByRole("dialog");
    await expect.element(dialog.getByLabelText("Lee's site")).toBeVisible();
    expect(dialog.getByLabelText("Sam's site").elements()).toHaveLength(0);
    expect(dialog.getByLabelText("Old site").elements()).toHaveLength(0);

    const submit = dialog.getByRole("button", { name: /^Add/ }).last();
    await expect.element(submit).toBeDisabled();
    await dialog.getByLabelText("Lee's site").click();
    await dialog.getByLabelText("Kim's site").click();
    await expect.element(submit).toMatchTextContent("Add 2 people");
    await submit.click();

    await vi.waitFor(() =>
      expect(mocks.addGroupMembers).toHaveBeenCalledWith({
        teamId,
        groupId: "g1",
        request: { tenantIds: ["t-lee", "t-kim"], staffSubjectIds: [] },
      })
    );
    expect(mocks.addGroupMembers).toHaveBeenCalledTimes(1);
    await expect.element(dialog).not.toBeInTheDocument();
  });

  it("adds no one on a failure, says so, and stays open", async () => {
    mocks.addGroupMembers.mockRejectedValue({ status: 500, body: {} });
    await render(TeamGroupDetail, props());

    await page.getByRole("button", { name: "Add staff" }).click();
    const dialog = page.getByRole("dialog");
    await dialog.getByLabelText("Rae").click();
    await dialog.getByRole("button", { name: "Add 1 staff member" }).click();

    await expect
      .element(dialog.getByRole("alert"))
      .toMatchTextContent("Could not add the staff. No one was added. Try again.");
    expect(mocks.addGroupMembers).toHaveBeenCalledWith({
      teamId,
      groupId: "g1",
      request: { tenantIds: [], staffSubjectIds: ["rae"] },
    });
    await expect.element(dialog).toBeVisible();
  });

  it("says why nothing can be added once everyone is in the group", async () => {
    await render(
      TeamGroupDetail,
      props({ sites: [site("t-sam", "Sam's site")], staff: [member("jo", "Jo")] })
    );

    await expect
      .element(page.getByText("Every person that the team follows is in this group."))
      .toBeVisible();
    await expect
      .element(page.getByText("Every current staff member is in this group."))
      .toBeVisible();
    expect(page.getByRole("button", { name: "Add people" }).elements()).toHaveLength(0);
  });
});
