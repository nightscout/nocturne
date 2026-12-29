import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { remoteCommand } from "#lib/test-stubs/remote-resource.js";
import type { TeamGroup, TeamStaffMember } from "@nocturne/api-client";

const mocks = vi.hoisted(() => ({
  updateStaff: vi.fn(),
  removeStaff: vi.fn(),
  removeManager: vi.fn(),
  setStaffReach: vi.fn(),
}));

vi.mock("#lib/api/generated/teams.generated.remote.js", () => ({
  updateStaff: (arg: unknown) => remoteCommand(mocks.updateStaff)(arg),
  removeStaff: (arg: unknown) => remoteCommand(mocks.removeStaff)(arg),
  removeManager: (arg: unknown) => remoteCommand(mocks.removeManager)(arg),
  setStaffReach: (arg: unknown) => remoteCommand(mocks.setStaffReach)(arg),
}));

import TeamStaffSection from "./TeamStaffSection.svelte";
import TeamManagersSection from "./TeamManagersSection.svelte";
import StaffReachLine from "./StaffReachLine.svelte";

const teamId = "11111111-1111-1111-1111-111111111111";
const jo = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
const roles = [
  { slug: "caretaker", name: "Caretaker", permissions: ["glucose.read", "treatments.readwrite"] },
  { slug: "viewer", name: "Viewer", permissions: ["glucose.read"] },
];

function staffMember(overrides: Partial<TeamStaffMember> = {}): TeamStaffMember {
  return {
    subjectId: jo,
    displayName: "Jo",
    narrowing: { limitTo24Hours: false },
    hasEnded: false,
    sitesApproved: 2,
    sitesPending: 1,
    sitesBlocked: 0,
    ...overrides,
  };
}

const dialog = () => page.getByRole("alertdialog");

describe("TeamStaffSection", () => {
  const onInvite = vi.fn();
  const props = (overrides: Record<string, unknown> = {}) => ({
    teamId,
    teamName: "Clinic",
    staff: [staffMember()],
    groups: [] as TeamGroup[],
    roles,
    narrowsToGroups: false,
    onInvite,
    ...overrides,
  });

  beforeEach(() => {
    onInvite.mockReset();
    mocks.updateStaff.mockReset().mockResolvedValue(undefined);
    mocks.removeStaff.mockReset().mockResolvedValue(undefined);
  });

  it("offers an invite from the empty state", async () => {
    await render(TeamStaffSection, props({ staff: [] }));

    await expect
      .element(page.getByRole("heading", { name: "This team has no staff" }))
      .toBeVisible();
    await page.getByRole("button", { name: "Invite a staff member" }).click();
    expect(onInvite).toHaveBeenCalledOnce();
  });

  it("shows each staff member's narrowing, reach and groups", async () => {
    await render(
      TeamStaffSection,
      props({
        staff: [staffMember({ narrowing: { roleCeilingSlug: "viewer", limitTo24Hours: true } })],
        groups: [{ id: "g1", name: "Cabin 4", staff: [{ subjectId: jo }], people: [] }],
      })
    );

    await expect.element(page.getByText(/No more than the role Viewer/)).toBeVisible();
    await expect.element(page.getByText(/Approved at 2 sites\./)).toBeVisible();
    await expect.element(page.getByText(/Waits for approval at 1 site\./)).toBeVisible();
    await expect
      .element(page.getByRole("list", { name: "Groups of Jo" }))
      .toMatchTextContent("Cabin 4");
  });

  it("says a staff member in no group sees no one when the team narrows to groups", async () => {
    await render(
      TeamStaffSection,
      props({ narrowsToGroups: true, staff: [staffMember({ inNoGroup: true })] })
    );

    await expect
      .element(page.getByText(/In no group\. Sees no one through the team\./))
      .toBeVisible();
  });

  it("marks a staff member whose access ended", async () => {
    await render(TeamStaffSection, props({ staff: [staffMember({ hasEnded: true })] }));

    await expect.element(page.getByText("Access ended", { exact: true })).toBeVisible();
    expect(page.getByText(/Approved at/).elements()).toHaveLength(0);
  });

  it("edits a staff member in place and saves the narrowing", async () => {
    await render(TeamStaffSection, props());

    await page.getByRole("button", { name: "Edit Jo" }).click();
    const form = page.getByRole("form", { name: "Change the access of Jo" });
    await expect.element(form).toBeVisible();
    await form.getByLabelText("Only the last 24 hours").click();
    await form.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() =>
      expect(mocks.updateStaff).toHaveBeenCalledWith({
        teamId,
        subjectId: jo,
        request: {
          roleCeilingSlug: undefined,
          limitTo24Hours: true,
          endsAt: undefined,
          seen: { roleCeilingSlug: undefined, limitTo24Hours: false, endsAt: undefined },
        },
      })
    );
    await expect.element(form).not.toBeInTheDocument();
    await expect.element(page.getByRole("button", { name: "Edit Jo" })).toHaveFocus();
  });

  it("sends what the form showed when it opened, also when the staff are read again", async () => {
    const shown = {
      roleCeilingSlug: "viewer",
      limitTo24Hours: false,
      endsAt: "2099-03-10T10:30:00.123Z",
    };
    const screen = await render(
      TeamStaffSection,
      props({ staff: [staffMember({ narrowing: shown })] })
    );

    await page.getByRole("button", { name: "Edit Jo" }).click();
    await screen.rerender(
      props({
        staff: [
          staffMember({
            narrowing: { roleCeilingSlug: "caretaker", limitTo24Hours: true, endsAt: undefined },
          }),
        ],
      })
    );
    const form = page.getByRole("form", { name: "Change the access of Jo" });
    await form.getByLabelText("Only the last 24 hours").click();
    await form.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() =>
      expect(mocks.updateStaff).toHaveBeenCalledWith({
        teamId,
        subjectId: jo,
        request: { ...shown, limitTo24Hours: true, seen: shown },
      })
    );
  });

  it("keeps the form open with the reason when saving fails", async () => {
    mocks.updateStaff.mockRejectedValue({ status: 500, body: {} });
    await render(TeamStaffSection, props());

    await page.getByRole("button", { name: "Edit Jo" }).click();
    await page.getByRole("button", { name: "Save" }).click();

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("Could not save the change. Try again.");
    await expect.element(page.getByRole("form", { name: "Change the access of Jo" })).toBeVisible();
  });

  it("removes a staff member only after the confirmation", async () => {
    await render(TeamStaffSection, props());

    await page.getByRole("button", { name: "Remove Jo" }).click();
    await expect.element(dialog()).toMatchTextContent("Remove Jo from Clinic?");
    expect(mocks.removeStaff).not.toHaveBeenCalled();
    await dialog().getByRole("button", { name: "Remove staff member" }).click();

    await vi.waitFor(() =>
      expect(mocks.removeStaff).toHaveBeenCalledWith({ teamId, subjectId: jo })
    );
  });

  it("offers a search from eleven staff", async () => {
    const many = Array.from({ length: 11 }, (_, i) =>
      staffMember({ subjectId: `s${i}`, displayName: i === 0 ? "Robin" : `Member ${i}` })
    );
    await render(TeamStaffSection, props({ staff: many }));

    await page.getByLabelText("Search staff").fill("rob");

    await expect.element(page.getByRole("button", { name: "Edit Robin" })).toBeVisible();
    expect(page.getByRole("button", { name: "Edit Member 1" }).elements()).toHaveLength(0);
  });
});

describe("TeamManagersSection", () => {
  beforeEach(() => {
    mocks.removeManager.mockReset().mockResolvedValue(undefined);
  });

  it("marks the caller and offers to remove only the others", async () => {
    await render(TeamManagersSection, {
      teamId,
      teamName: "Clinic",
      managers: [
        { subjectId: "me", displayName: "Alex" },
        { subjectId: "kim", displayName: "Kim" },
      ],
      callerId: "me",
    });

    await expect.element(page.getByText("You", { exact: true })).toBeVisible();
    expect(page.getByRole("button", { name: "Remove Alex" }).elements()).toHaveLength(0);

    await page.getByRole("button", { name: "Remove Kim" }).click();
    await dialog().getByRole("button", { name: "Remove manager" }).click();

    await vi.waitFor(() =>
      expect(mocks.removeManager).toHaveBeenCalledWith({ teamId, subjectId: "kim" })
    );
  });

  it("lists only names, with no actions, for a member who is not a manager", async () => {
    await render(TeamManagersSection, {
      teamId,
      teamName: "Clinic",
      managerNames: ["Alex", "Kim"],
      callerId: "jo",
    });

    await expect.element(page.getByText("Kim")).toBeVisible();
    expect(page.getByRole("button").elements()).toHaveLength(0);
  });
});

describe("StaffReachLine", () => {
  beforeEach(() => {
    mocks.setStaffReach.mockReset().mockResolvedValue(undefined);
  });

  it("states the reach and changes it after saying what is lost", async () => {
    await render(StaffReachLine, { teamId, staffReach: "every_person", accessesOutsideGroups: 3 });

    await expect
      .element(page.getByTestId("staff-reach"))
      .toMatchTextContent("Staff see every person the team follows.");
    await page.getByRole("button", { name: "Change" }).click();

    const save = page.getByRole("button", { name: "Change setting" });
    await expect.element(save).toBeDisabled();
    await page.getByText("Staff see only the people in their groups", { exact: true }).click();
    await expect
      .element(
        page.getByText(
          "Staff lose 3 accesses through the team to people that they are not in a group with."
        )
      )
      .toBeVisible();
    await save.click();

    await vi.waitFor(() =>
      expect(mocks.setStaffReach).toHaveBeenCalledWith({
        teamId,
        request: { staffReach: "their_groups" },
      })
    );
    await expect.element(save).not.toBeInTheDocument();
  });

  it("says no one loses access when nothing is outside the groups", async () => {
    await render(StaffReachLine, { teamId, staffReach: "every_person", accessesOutsideGroups: 0 });

    await page.getByRole("button", { name: "Change" }).click();
    await page.getByText("Staff see only the people in their groups", { exact: true }).click();

    await expect
      .element(page.getByText("No staff member loses access through the team now."))
      .toBeVisible();
  });

  it("keeps the dialog open with the reason when the change fails", async () => {
    mocks.setStaffReach.mockRejectedValue({ status: 500, body: {} });
    await render(StaffReachLine, { teamId, staffReach: "their_groups", accessesOutsideGroups: 0 });

    await page.getByRole("button", { name: "Change" }).click();
    await page.getByText("Staff see every person the team follows", { exact: true }).click();
    await page.getByRole("button", { name: "Change setting" }).click();

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("Could not change the setting. Try again.");
  });

  it("keeps the dialog open with what the person chose when the team changed at the same time", async () => {
    mocks.setStaffReach.mockRejectedValue({
      status: 409,
      body: { message: "English detail", code: "team_changed_meanwhile" },
    });
    await render(StaffReachLine, { teamId, staffReach: "every_person", accessesOutsideGroups: 0 });

    await page.getByRole("button", { name: "Change" }).click();
    const theirGroups = page.getByRole("radio", {
      name: /Staff see only the people in their groups/,
    });
    await theirGroups.click();
    await page.getByRole("button", { name: "Change setting" }).click();

    await expect
      .element(page.getByRole("alert"))
      .toMatchTextContent("The team changed at the same time. Try again.");
    await expect.element(theirGroups).toBeChecked();
  });
});
