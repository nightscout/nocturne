import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage } from "vitest/browser";
import { error } from "@sveltejs/kit";
import { page } from "$app/state";
import {
  MemberReasonKind,
  RoleAccessLevel,
  type LockedOutMember,
  type MemberInviteInfo,
  type MembershipRequestDto,
  type TenantMemberDto,
  type TenantRoleDto,
  type TenantTeamAccess,
  type TenantTeamStaffBlock,
  type UpdateMemberRequest,
} from "@nocturne/api-client";
import { pendingQuery, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";
import { accessEndInstant } from "#lib/components/members/access-end.js";

const mocks = vi.hoisted(() => ({
  getMembers: vi.fn(),
  getRoles: vi.fn(),
  getPendingRequests: vi.fn(),
  updateMember: vi.fn(),
  removeMember: vi.fn(),
  revokeInvite: vi.fn(),
  approveRequest: vi.fn(),
  getLockedOutMembers: vi.fn(),
  stopTeamAccess: vi.fn(),
  refreshTeamAccess: vi.fn(),
  approveTeamStaff: vi.fn(),
  declineTeamStaff: vi.fn(),
  setTeamStaffRule: vi.fn(),
  editTeamAccess: vi.fn(),
  blockTeamStaff: vi.fn(),
  unblockTeamStaff: vi.fn(),
}));

let members: TenantMemberDto[];
let unread: unknown;
/** Replaces one read of the page by name; every other read answers. */
let reads: Record<string, unknown> = {};
let invites: MemberInviteInfo[] = [];
let lockedOut: LockedOutMember[] = [];
let pendingRequests: MembershipRequestDto[] = [];
let teamAccess: TenantTeamAccess[] = [];
let staffBlocks: TenantTeamStaffBlock[] = [];

const viewer: TenantRoleDto = {
  id: "22222222-2222-2222-2222-222222222222",
  name: "Viewer",
  slug: "viewer",
  permissions: ["glucose.read"],
  accessLevel: RoleAccessLevel.ReadOnly,
  canGrant: true,
};

const owner: TenantRoleDto = {
  id: "11111111-1111-1111-1111-111111111111",
  name: "Owner",
  slug: "owner",
  permissions: ["*"],
  accessLevel: RoleAccessLevel.Manage,
  canGrant: true,
};
let roles: TenantRoleDto[] = [viewer];

vi.mock("#lib/api/generated/memberInvites.generated.remote.js", () => ({
  getMembers: () => {
    mocks.getMembers();
    return reads.members ?? unread ?? remoteQuery(() => members);
  },
  listInvites: () => reads.invites ?? remoteQuery(() => invites),
  getTeamAccess: () => {
    return (
      reads.teams ?? remoteQuery(() => teamAccess, { refresh: () => mocks.refreshTeamAccess() })
    );
  },
  getTeamStaffBlocks: () => reads.blocks ?? remoteQuery(() => staffBlocks),
  blockTeamStaff: mocks.blockTeamStaff,
  unblockTeamStaff: mocks.unblockTeamStaff,
  stopTeamAccess: (teamId: string) => mocks.stopTeamAccess(teamId),
  approveTeamStaff: mocks.approveTeamStaff,
  declineTeamStaff: mocks.declineTeamStaff,
  setTeamStaffRule: mocks.setTeamStaffRule,
  editTeamAccess: mocks.editTeamAccess,
  revokeInvite: mocks.revokeInvite,
  createInvite: vi.fn(),
  removeMember: mocks.removeMember,
  updateMember: mocks.updateMember,
}));
vi.mock("#lib/api/generated/roles.generated.remote.js", () => ({
  getRoles: () => {
    mocks.getRoles();
    return reads.roles ?? remoteQuery(() => roles);
  },
}));
vi.mock("#lib/api/generated/shareLinks.generated.remote.js", () => ({
  getShareLink: () => unread ?? remoteQuery(() => null),
}));
vi.mock("#lib/api/generated/membershipRequests.generated.remote.js", () => ({
  getPendingRequests: () => {
    mocks.getPendingRequests();
    return reads.requests ?? remoteQuery(() => pendingRequests);
  },
  approveRequest: mocks.approveRequest,
  denyRequest: () => Promise.resolve(),
}));
vi.mock("#lib/api/generated/memberRecoveries.generated.remote.js", () => ({
  getLockedOutMembers: () => {
    mocks.getLockedOutMembers();
    return remoteQuery(() => lockedOut);
  },
  issueRecoveryCode: vi.fn(),
}));
vi.mock("$app/state", async () => {
  const stub = await vi.importActual<typeof import("$app/state")>("$app/state");
  const { reactiveFields } = await import("#lib/test-stubs/reactive-fields.svelte.js");
  return { ...stub, page: reactiveFields({ ...stub.page }) };
});
vi.mock("@nocturne/coach", () => ({ coachmark: () => () => {} }));
vi.mock("#lib/components/members/PublicAccessCard.svelte", () => ({ default: () => {} }));
vi.mock("#lib/components/members/MembershipRequestsCard.svelte", () => ({ default: () => {} }));
vi.mock("#lib/components/members/GuestLinksSection.svelte", () => ({ default: () => {} }));
vi.mock("#lib/components/members/WrappedLinksSection.svelte", () => ({ default: () => {} }));
vi.mock("#lib/components/members/RolesSection.svelte", () => ({ default: () => {} }));

import MembersPage from "./+page.svelte";

const member: TenantMemberDto = {
  id: "33333333-3333-3333-3333-333333333333",
  subjectId: "44444444-4444-4444-4444-444444444444",
  name: "Alex",
  roles: [{ roleId: viewer.id, slug: viewer.slug, name: viewer.name }],
  directPermissions: [],
  limitTo24Hours: false,
};

function expectOneSave(request: UpdateMemberRequest) {
  expect(mocks.updateMember.mock.calls).toEqual([
    [{ id: member.id, request: { clearAccessEnd: false, ...request } }],
  ]);
}

async function expandMember() {
  await render(MembersPage);
  await browserPage.getByRole("button", { name: "Edit" }).click();
  await expect.element(browserPage.getByText("Only last 24 hours")).toBeVisible();
}

describe("members page saving a member", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    page.data.effectivePermissions = ["members.manage"];
    page.data.user = { subjectId: "55555555-5555-5555-5555-555555555555" };
    members = [member];
    mocks.updateMember.mockResolvedValue(undefined);
  });

  it.each([
    ["members.manage", 1],
    ["sharing.manage", 0],
  ])("offers the removal of a member to a caller who holds %s: %i", async (held, shown) => {
    page.data.effectivePermissions = [held];
    await render(MembersPage);

    await expect.element(browserPage.getByRole("group", { name: "Alex" })).toBeVisible();
    expect(browserPage.getByRole("button", { name: "Remove member" }).elements()).toHaveLength(
      shown
    );
  });

  it("saves only the 24-hour limit when that is all that changed", async () => {
    await expandMember();
    await browserPage.getByText("Only last 24 hours").click();
    await browserPage.getByRole("button", { name: "Save" }).click();

    await expect.element(browserPage.getByText("Member updated successfully.")).toBeVisible();
    expectOneSave({ limitTo24Hours: true });
  });

  it("sends the roles and nothing else when only a role changed", async () => {
    await expandMember();
    await browserPage.getByText("Viewer", { exact: true }).last().click();
    await browserPage.getByRole("button", { name: "Save" }).click();

    await expect.element(browserPage.getByText("Member updated successfully.")).toBeVisible();
    expectOneSave({ roleIds: [], seenRoleIds: [viewer.id!] });
  });

  it("sends the direct permissions and nothing else when only a permission changed", async () => {
    members = [{ ...member, roles: [], directPermissions: ["glucose.read"] }];
    await expandMember();
    await browserPage.getByRole("button", { name: "Direct permissions (advanced)" }).click();
    await browserPage.getByRole("button", { name: "Read", exact: true }).click();
    await browserPage.getByRole("option", { name: "Read & write", exact: true }).click();
    await browserPage.getByRole("button", { name: "Save" }).click();

    await expect.element(browserPage.getByText("Member updated successfully.")).toBeVisible();
    expectOneSave({
      directPermissions: ["glucose.read", "glucose.readwrite"],
      seenDirectPermissions: ["glucose.read"],
    });
  });

  it("sends the end and nothing else when only the end changed", async () => {
    await render(MembersPage);
    await browserPage.getByRole("button", { name: "Edit" }).click();
    await browserPage.getByLabelText("Access ends (optional)").fill("2099-07-14");
    await browserPage.getByRole("button", { name: "Save" }).click();

    await expect.element(browserPage.getByText("Member updated successfully.")).toBeVisible();
    expectOneSave({ accessEndsAt: accessEndInstant("2099-07-14") });
  });

  it("removes the end by asking to clear it", async () => {
    members = [{ ...member, accessEndsAt: accessEndInstant("2099-07-14") }];
    await render(MembersPage);
    await browserPage.getByRole("button", { name: "Edit" }).click();
    await browserPage.getByRole("button", { name: "Remove the end date" }).click();
    await browserPage.getByRole("button", { name: "Save" }).click();

    await expect.element(browserPage.getByText("Member updated successfully.")).toBeVisible();
    expectOneSave({ clearAccessEnd: true });
  });

  it("reports an end the server refused on the card instead of claiming success", async () => {
    mocks.updateMember.mockImplementation(async () =>
      error(
        403,
        "Your access ends on a date, so you cannot give anyone access that lasts longer than yours."
      )
    );

    await render(MembersPage);
    await browserPage.getByRole("button", { name: "Edit" }).click();
    await browserPage.getByLabelText("Access ends (optional)").fill("2099-07-14");
    await browserPage.getByRole("button", { name: "Save" }).click();

    await expect.element(browserPage.getByRole("alert")).toBeVisible();
    expect(browserPage.getByText("Member updated successfully.").elements()).toHaveLength(0);
  });

  it("reports a failed limit save on the card instead of claiming success", async () => {
    mocks.updateMember.mockImplementation(async () =>
      error(400, "The limit could not be applied.")
    );

    await expandMember();
    await browserPage.getByText("Only last 24 hours").click();
    await browserPage.getByRole("button", { name: "Save" }).click();

    await expect
      .element(browserPage.getByRole("alert"))
      .toMatchTextContent("The limit could not be applied.");
    expect(browserPage.getByText("Member updated successfully.").elements()).toHaveLength(0);
    await expect.element(browserPage.getByRole("button", { name: "Save" })).toBeVisible();
  });

  it("tells a caller who has access only through a team that they cannot give access", async () => {
    mocks.updateMember.mockImplementation(async () =>
      error(409, "Refused.", { code: "caller_access_from_team" })
    );

    await expandMember();
    await browserPage.getByText("Only last 24 hours").click();
    await browserPage.getByRole("button", { name: "Save" }).click();

    await expect
      .element(browserPage.getByRole("alert"))
      .toMatchTextContent(
        "You have access to this site only through a team, so you cannot give access to anyone."
      );
    expect(
      browserPage.getByText(/This member has access only through a team/).elements()
    ).toHaveLength(0);
  });

  it("tells a caller that the member they change has access only through a team", async () => {
    mocks.updateMember.mockImplementation(async () =>
      error(409, "Refused.", { code: "member_access_from_team" })
    );

    await expandMember();
    await browserPage.getByText("Only last 24 hours").click();
    await browserPage.getByRole("button", { name: "Save" }).click();

    await expect
      .element(browserPage.getByRole("alert"))
      .toMatchTextContent(
        "This member has access only through a team. To change it, stop the team's access to this site."
      );
    expect(
      browserPage.getByText(/You have access to this site only through a team/).elements()
    ).toHaveLength(0);
  });

  it("drops a failed save's message when the card is closed and reopened", async () => {
    mocks.updateMember.mockImplementation(async () => error(400, "Refused."));

    await expandMember();
    await browserPage.getByText("Viewer", { exact: true }).last().click();
    await browserPage.getByRole("button", { name: "Save" }).click();
    await expect.element(browserPage.getByRole("alert")).toMatchTextContent("Refused.");

    await browserPage.getByRole("button", { name: "Close" }).click();
    await browserPage.getByRole("button", { name: "Edit" }).click();
    await browserPage.getByText("Viewer", { exact: true }).last().click();

    await expect.element(browserPage.getByRole("button", { name: "Save" })).toBeVisible();
    expect(browserPage.getByRole("alert").elements()).toHaveLength(0);
  });
});

describe("members page saving several changes of a member at once", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    page.data.effectivePermissions = ["members.manage"];
    page.data.user = { subjectId: "55555555-5555-5555-5555-555555555555" };
    roles = [viewer, owner];
    mocks.updateMember.mockResolvedValue(undefined);
  });

  afterEach(() => {
    roles = [viewer];
  });

  it("sends the removed end and the owner role in one request", async () => {
    members = [{ ...member, accessEndsAt: accessEndInstant("2099-07-14") }];
    await render(MembersPage);
    await browserPage.getByRole("button", { name: "Edit" }).click();
    await browserPage.getByRole("button", { name: "Remove the end date" }).click();
    await browserPage.getByRole("checkbox", { name: "Owner" }).click();
    await browserPage.getByRole("button", { name: "Save" }).click();

    await expect.element(browserPage.getByText("Member updated successfully.")).toBeVisible();
    expectOneSave({
      roleIds: [viewer.id!, owner.id!],
      seenRoleIds: [viewer.id!],
      clearAccessEnd: true,
    });
  });

  it("sends the roles, the limit and the end in one request, and shows why all of it was refused", async () => {
    mocks.updateMember.mockImplementation(async () =>
      error(403, "Cannot remove a role you cannot grant.")
    );
    members = [
      {
        ...member,
        roles: [{ roleId: owner.id, slug: owner.slug, name: owner.name }],
      },
    ];
    await render(MembersPage);
    await browserPage.getByRole("button", { name: "Edit" }).click();
    await browserPage.getByRole("checkbox", { name: "Owner" }).click();
    await browserPage.getByRole("checkbox", { name: "Viewer" }).click();
    await browserPage.getByText("Only last 24 hours").click();
    await browserPage.getByLabelText("Access ends (optional)").fill("2099-07-14");
    await browserPage.getByRole("button", { name: "Save" }).click();

    await expect
      .element(browserPage.getByRole("alert"))
      .toMatchTextContent("Cannot remove a role you cannot grant.");
    expect(browserPage.getByText("Member updated successfully.").elements()).toHaveLength(0);
    expectOneSave({
      roleIds: [viewer.id!],
      seenRoleIds: [owner.id!],
      limitTo24Hours: true,
      accessEndsAt: accessEndInstant("2099-07-14"),
    });
  });
});

describe("members page approving a request", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    page.data.effectivePermissions = ["members.manage"];
    page.data.user = { subjectId: "55555555-5555-5555-5555-555555555555" };
    members = [member];
    pendingRequests = [{ id: "77777777-7777-7777-7777-777777777777", subjectName: "Sam" }];
    mocks.approveRequest.mockResolvedValue(undefined);
  });

  afterEach(() => {
    pendingRequests = [];
  });

  it("sends the instant the picked day ends with the approval", async () => {
    await render(MembersPage);
    await browserPage.getByRole("checkbox", { name: "Viewer" }).click();
    await browserPage.getByLabelText("Access ends (optional)").fill("2099-07-14");
    await browserPage.getByRole("button", { name: "Approve" }).click();

    await expect.element(browserPage.getByText("Membership request approved.")).toBeVisible();
    expect(mocks.approveRequest).toHaveBeenCalledWith({
      id: pendingRequests[0].id,
      request: { roleIds: [viewer.id], accessEndsAt: accessEndInstant("2099-07-14") },
    });
  });
});

describe("members page when the caller's own access ends", () => {
  const ownSubjectId = "55555555-5555-5555-5555-555555555555";
  const last = "2099-07-14";

  beforeEach(() => {
    vi.clearAllMocks();
    page.data.effectivePermissions = ["members.manage", "members.invite"];
    page.data.user = { subjectId: ownSubjectId };
    members = [
      member,
      {
        ...member,
        id: "66666666-6666-6666-6666-666666666666",
        subjectId: ownSubjectId,
        name: "Casey",
        accessEndsAt: accessEndInstant(last),
      },
    ];
  });

  it("limits another member's end to the caller's own last day", async () => {
    await render(MembersPage);
    await expect.element(browserPage.getByText("Casey")).toBeVisible();
    await browserPage.getByRole("button", { name: "Edit" }).first().click();

    await expect
      .element(browserPage.getByLabelText("Access ends (optional)"))
      .toHaveAttribute("max", last);
  });

  it("reads the ceiling from the caller's own row, not another member's", async () => {
    members = [
      { ...member, accessEndsAt: accessEndInstant("2098-01-01") },
      { ...members[1], accessEndsAt: undefined },
    ];
    await render(MembersPage);
    await expect.element(browserPage.getByText("Casey")).toBeVisible();
    await browserPage.getByRole("button", { name: "Edit" }).first().click();

    const field = browserPage.getByLabelText("Access ends (optional)");
    await expect.element(field).toBeVisible();
    await expect.element(field).not.toHaveAttribute("max");
    await expect
      .element(browserPage.getByText("Your own access ends", { exact: false }))
      .not.toBeInTheDocument();
  });

  it("limits a new invite to the caller's own last day", async () => {
    await render(MembersPage);
    await expect.element(browserPage.getByText("Casey")).toBeVisible();
    await browserPage.getByRole("button", { name: "Create invite link" }).click();

    await expect
      .element(browserPage.getByLabelText("Access ends (optional)"))
      .toHaveAttribute("max", last);
  });
});

describe("members page listing members", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    page.data.user = { subjectId: "55555555-5555-5555-5555-555555555555" };
    members = [member];
  });

  it("does not request or count members for a caller without a members or sharing scope", async () => {
    page.data.effectivePermissions = ["sharing.guest"];
    await render(MembersPage);

    await expect
      .element(browserPage.getByRole("heading", { name: "Sharing & privacy" }))
      .toBeVisible();
    expect(mocks.getMembers).not.toHaveBeenCalled();
    expect(browserPage.getByText(/\d+ members?$/).elements()).toHaveLength(0);
  });

  it("requests and counts members for a caller with members.manage", async () => {
    page.data.effectivePermissions = ["members.manage"];
    await render(MembersPage);

    await expect.element(browserPage.getByText("1 member", { exact: true })).toBeVisible();
    expect(mocks.getMembers).toHaveBeenCalled();
  });
});

describe("members page loading roles and pending requests", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    page.data.user = { subjectId: "55555555-5555-5555-5555-555555555555" };
    members = [member];
  });

  it("requests roles for a caller with members.invite and no roles.manage", async () => {
    page.data.effectivePermissions = ["members.invite"];
    await render(MembersPage);

    await expect.element(browserPage.getByText("1 member", { exact: true })).toBeVisible();
    await browserPage.getByRole("button", { name: "Create invite link" }).click();

    await expect.element(browserPage.getByText("Viewer", { exact: true }).last()).toBeVisible();
    expect(mocks.getRoles).toHaveBeenCalled();
    expect(mocks.getPendingRequests).not.toHaveBeenCalled();
  });

  it("requests neither roles nor pending requests for a caller with only sharing.manage", async () => {
    page.data.effectivePermissions = ["sharing.manage"];
    await render(MembersPage);

    await expect
      .element(browserPage.getByRole("heading", { name: "Sharing & privacy" }))
      .toBeVisible();
    expect(mocks.getRoles).not.toHaveBeenCalled();
    expect(mocks.getPendingRequests).not.toHaveBeenCalled();
  });

  it("requests pending requests for a caller with members.manage", async () => {
    page.data.effectivePermissions = ["members.manage"];
    await render(MembersPage);

    await expect.element(browserPage.getByText("1 member", { exact: true })).toBeVisible();
    expect(mocks.getPendingRequests).toHaveBeenCalled();

    await browserPage.getByRole("button", { name: "Edit" }).click();
    await expect.element(browserPage.getByText("Viewer", { exact: true }).last()).toBeVisible();
    expect(mocks.getRoles).toHaveBeenCalled();
  });
});

describe("members page listing members who cannot sign in", () => {
  const stuck: LockedOutMember = {
    subjectId: "66666666-6666-6666-6666-666666666666",
    name: "Sam",
    username: "sam",
    hasRecoveryCodes: false,
  };

  beforeEach(() => {
    vi.clearAllMocks();
    page.data.user = { subjectId: "55555555-5555-5555-5555-555555555555" };
    members = [member];
    lockedOut = [stuck];
    page.data.isHandedOffSession = false;
  });

  it("lists them on a handed-off session and offers a sign-in in place of the recovery link", async () => {
    page.data.effectivePermissions = ["members.manage"];
    page.data.isHandedOffSession = true;
    await render(MembersPage);

    await expect.element(browserPage.getByText("Sam", { exact: true })).toBeVisible();
    await expect
      .element(browserPage.getByText("Sign in again to make a recovery link."))
      .toBeVisible();
    expect(browserPage.getByRole("button", { name: "Create link" }).elements()).toHaveLength(0);
    page.data.isHandedOffSession = false;
  });

  it("shows them to a caller with members.manage", async () => {
    page.data.effectivePermissions = ["members.manage"];
    await render(MembersPage);

    await expect.element(browserPage.getByText("Members who cannot sign in")).toBeVisible();
    await expect.element(browserPage.getByText("Sam", { exact: true })).toBeVisible();
  });

  it("shows nothing to a caller with members.manage when nobody is stuck", async () => {
    page.data.effectivePermissions = ["members.manage"];
    lockedOut = [];
    await render(MembersPage);

    await expect.element(browserPage.getByText("1 member", { exact: true })).toBeVisible();
    expect(mocks.getLockedOutMembers).toHaveBeenCalled();
    expect(browserPage.getByText("Members who cannot sign in").elements()).toHaveLength(0);
  });

  it("neither requests nor shows them for a caller who can only invite", async () => {
    page.data.effectivePermissions = ["members.invite"];
    await render(MembersPage);

    await expect.element(browserPage.getByText("1 member", { exact: true })).toBeVisible();
    expect(mocks.getLockedOutMembers).not.toHaveBeenCalled();
    expect(browserPage.getByText("Members who cannot sign in").elements()).toHaveLength(0);
  });
});

describe("members page linking to the member history", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    page.data.user = { subjectId: "55555555-5555-5555-5555-555555555555" };
    members = [member];
    lockedOut = [];
  });

  it("links the page and each member to the history for a caller with members.manage", async () => {
    page.data.effectivePermissions = ["members.manage"];
    await render(MembersPage);

    await expect.element(browserPage.getByText("1 member", { exact: true })).toBeVisible();
    const historyLink = browserPage.getByRole("link", { name: /Member history/ });
    await expect.element(historyLink).toHaveAttribute("href", "/settings/members/history");
    await expect
      .element(browserPage.getByRole("link", { name: "View history for Alex" }))
      .toHaveAttribute(
        "href",
        expect.stringContaining(`/settings/members/history?member=${member.subjectId}`)
      );
  });

  it("offers neither link without members.manage", async () => {
    page.data.effectivePermissions = ["members.invite"];
    await render(MembersPage);

    await expect.element(browserPage.getByText("1 member", { exact: true })).toBeVisible();
    expect(browserPage.getByRole("link", { name: /Member history/ }).elements()).toHaveLength(0);
    expect(
      browserPage.getByRole("link", { name: "View history for Alex" }).elements()
    ).toHaveLength(0);
  });
});

describe("members page recovery email badge", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    page.data.user = { subjectId: "55555555-5555-5555-5555-555555555555" };
    members = [{ ...member, hasConfirmedRecoveryEmail: false }];
    lockedOut = [];
  });

  it("marks a member with no confirmed recovery email for a caller with members.manage", async () => {
    page.data.effectivePermissions = ["members.manage"];
    await render(MembersPage);

    await expect.element(browserPage.getByText("No recovery email")).toBeVisible();
  });

  it("shows nothing for a caller who can only share, even if the list carried the flag", async () => {
    page.data.effectivePermissions = ["sharing.manage"];
    await render(MembersPage);

    await expect.element(browserPage.getByText("Alex", { exact: true })).toBeVisible();
    expect(browserPage.getByText("No recovery email").elements()).toHaveLength(0);
  });

  it("shows nothing for a member the list does not report on", async () => {
    page.data.effectivePermissions = ["members.manage"];
    members = [{ ...member, hasConfirmedRecoveryEmail: undefined }];
    await render(MembersPage);

    await expect.element(browserPage.getByText("Alex", { exact: true })).toBeVisible();
    expect(browserPage.getByText("No recovery email").elements()).toHaveLength(0);
  });
});

describe("members page listing the teams with access", () => {
  const clinicId = "66666666-6666-6666-6666-666666666666";
  const clinic: TenantTeamAccess = {
    teamId: clinicId,
    teamName: "Clinic",
    roles: [
      { id: viewer.id, name: "Viewer", slug: "viewer" },
      { id: "77777777-7777-7777-7777-777777777777", name: "Caretaker", slug: "caretaker" },
    ],
    limitTo24Hours: true,
    accessEndsAt: "2099-01-01T00:00:00Z",
    hasEnded: false,
    approvedByName: "Sam",
    givenAt: "2026-11-01T00:00:00Z",
  };

  beforeEach(() => {
    vi.clearAllMocks();
    page.data.user = { subjectId: "55555555-5555-5555-5555-555555555555" };
    members = [member];
    lockedOut = [];
    teamAccess = [clinic];
    mocks.stopTeamAccess.mockResolvedValue(undefined);
  });

  afterEach(() => {
    teamAccess = [];
  });

  it("lists a team as one row in its own section, apart from the people", async () => {
    page.data.effectivePermissions = ["members.manage"];
    await render(MembersPage);

    await expect.element(browserPage.getByRole("heading", { name: "Teams" })).toBeVisible();
    await expect.element(browserPage.getByText("Clinic", { exact: true })).toBeVisible();
    await expect.element(browserPage.getByText("Roles: Viewer and Caretaker")).toBeVisible();
    await expect
      .element(browserPage.getByText("Only the last 24 hours", { exact: false }))
      .toBeVisible();
    await expect.element(browserPage.getByText("Access ends", { exact: false })).toBeVisible();
    await expect.element(browserPage.getByText("Approved by Sam", { exact: false })).toBeVisible();
    await expect.element(browserPage.getByText("1 member", { exact: true })).toBeVisible();
    expect(browserPage.getByText("Clinic", { exact: true }).elements()).toHaveLength(1);
  });

  it("says a team's access has ended when the API says so", async () => {
    teamAccess = [{ ...clinic, hasEnded: true }];
    page.data.effectivePermissions = ["members.manage"];
    await render(MembersPage);

    await expect.element(browserPage.getByText("Access ended", { exact: false })).toBeVisible();
    expect(browserPage.getByText("Access ends", { exact: false }).elements()).toHaveLength(0);
  });

  it("shows no Teams section when no team has access", async () => {
    teamAccess = [];
    page.data.effectivePermissions = ["members.manage"];
    await render(MembersPage);

    await expect.element(browserPage.getByText("Alex", { exact: true })).toBeVisible();
    expect(browserPage.getByRole("heading", { name: "Teams" }).elements()).toHaveLength(0);
  });

  it("stops the access only after a confirmation that names the team and states what follows", async () => {
    page.data.effectivePermissions = ["members.manage"];
    await render(MembersPage);

    await browserPage.getByRole("button", { name: "Stop the access of Clinic" }).click();

    const dialog = browserPage.getByRole("alertdialog");
    await expect.element(dialog).toMatchTextContent("Stop the access of Clinic?");
    await expect.element(dialog).toMatchTextContent("The staff of the team lose access at once.");
    await expect.element(dialog).toMatchTextContent("A manager of the team must ask again.");
    expect(mocks.stopTeamAccess).not.toHaveBeenCalled();

    await dialog.getByRole("button", { name: "Stop access" }).click();

    await vi.waitFor(() => expect(mocks.stopTeamAccess).toHaveBeenCalledWith(clinicId));
  });

  it("does not stop the access when the confirmation is cancelled", async () => {
    page.data.effectivePermissions = ["members.manage"];
    await render(MembersPage);

    await browserPage.getByRole("button", { name: "Stop the access of Clinic" }).click();
    await browserPage.getByRole("alertdialog").getByRole("button", { name: "Cancel" }).click();

    await expect.element(browserPage.getByRole("alertdialog")).not.toBeInTheDocument();
    expect(mocks.stopTeamAccess).not.toHaveBeenCalled();
  });

  it("shows the team but no Stop access to a caller who may only invite", async () => {
    page.data.effectivePermissions = ["members.invite"];
    await render(MembersPage);

    await expect.element(browserPage.getByText("Clinic", { exact: true })).toBeVisible();
    expect(browserPage.getByRole("button", { name: /Stop the access of/ }).elements()).toHaveLength(
      0
    );
  });

  it("shows the team but no Stop access to a caller who may only manage sharing", async () => {
    page.data.effectivePermissions = ["sharing.manage"];
    await render(MembersPage);

    await expect.element(browserPage.getByText("Clinic", { exact: true })).toBeVisible();
    expect(browserPage.getByRole("button", { name: /Stop the access of/ }).elements()).toHaveLength(
      0
    );
  });

  it("reports a refused stop on the page", async () => {
    mocks.stopTeamAccess.mockRejectedValue(new Error("down"));
    page.data.effectivePermissions = ["members.manage"];
    await render(MembersPage);

    await browserPage.getByRole("button", { name: "Stop the access of Clinic" }).click();
    await browserPage.getByRole("alertdialog").getByRole("button", { name: "Stop access" }).click();

    await expect
      .element(
        browserPage.getByText("Failed to stop the access of the team. Try again.", { exact: false })
      )
      .toBeVisible();
  });

  it("says the team no longer has access, and reads the list again, when the stop finds it gone", async () => {
    mocks.stopTeamAccess.mockRejectedValue({ status: 404, body: { message: "Not found" } });
    page.data.effectivePermissions = ["members.manage"];
    await render(MembersPage);

    await browserPage.getByRole("button", { name: "Stop the access of Clinic" }).click();
    await browserPage.getByRole("alertdialog").getByRole("button", { name: "Stop access" }).click();

    await expect.element(browserPage.getByText("This team no longer has access.")).toBeVisible();
    expect(mocks.refreshTeamAccess).toHaveBeenCalled();
  });

  it("says the person may not do this, and does not read the list again, when the stop is refused", async () => {
    mocks.stopTeamAccess.mockRejectedValue({
      status: 403,
      body: { message: "English detail", code: "missing_scope" },
    });
    page.data.effectivePermissions = ["members.manage"];
    await render(MembersPage);

    await browserPage.getByRole("button", { name: "Stop the access of Clinic" }).click();
    await browserPage.getByRole("alertdialog").getByRole("button", { name: "Stop access" }).click();

    await expect
      .element(browserPage.getByText("You do not have permission to do this."))
      .toBeVisible();
    expect(browserPage.getByText("English detail").elements()).toHaveLength(0);
    expect(mocks.refreshTeamAccess).not.toHaveBeenCalled();
  });

  it("keeps the Teams section outside the Members & invites block", async () => {
    page.data.effectivePermissions = ["members.manage"];
    await render(MembersPage);

    const teams = browserPage.getByRole("heading", { name: "Teams" });
    await expect.element(teams).toBeVisible();
    const block = browserPage
      .getByRole("heading", { name: "Members & invites" })
      .element().parentElement!;
    expect(block.contains(teams.element())).toBe(false);
  });
});

describe("members page listing the people an owner stopped", () => {
  const ownSubjectId = "55555555-5555-5555-5555-555555555555";
  const wrenId = "99999999-9999-9999-9999-999999999999";
  const ownerRole = { roleId: owner.id, name: "Owner", slug: "owner", permissions: ["*"] };
  const viewerRole = {
    roleId: viewer.id,
    name: "Viewer",
    slug: "viewer",
    permissions: ["glucose.read"],
  };
  const caller = (reasons: TenantMemberDto["reasons"]): TenantMemberDto => ({
    ...member,
    id: "77777777-7777-7777-7777-777777777777",
    subjectId: ownSubjectId,
    name: "Casey",
    roles: [ownerRole],
    hasDirect: true,
    reasons,
  });
  const wren: TenantTeamStaffBlock = {
    subjectId: wrenId,
    displayName: "Wren",
    blockedAt: "2026-11-20T10:00:00Z",
    blockedBySubjectId: ownSubjectId,
    blockedByName: "Casey",
  };
  const section = () => browserPage.getByRole("list", { name: "People you stopped" });

  beforeEach(() => {
    vi.clearAllMocks();
    page.data.effectivePermissions = ["members.manage"];
    page.data.user = { subjectId: ownSubjectId };
    lockedOut = [];
    pendingRequests = [];
    roles = [viewer, owner];
    members = [
      member,
      caller([{ kind: MemberReasonKind.Direct, roles: [ownerRole], hasEnded: false }]),
    ];
    staffBlocks = [wren];
    mocks.unblockTeamStaff.mockResolvedValue(undefined);
  });

  afterEach(() => {
    staffBlocks = [];
    roles = [viewer];
  });

  it("lists each person stopped, with who stopped them and when", async () => {
    await render(MembersPage);

    await expect
      .element(browserPage.getByRole("heading", { name: "People you stopped" }))
      .toBeVisible();
    await expect
      .element(
        browserPage.getByText(
          "These people cannot see this site through any team. Access they have through you directly does not change."
        )
      )
      .toBeVisible();
    await expect.element(section()).toMatchTextContent("Wren");
    await expect.element(section()).toMatchTextContent("Stopped by Casey");
    await expect.element(section()).toMatchTextContent("2026");
  });

  it("names a deleted member who stopped a person", async () => {
    staffBlocks = [{ ...wren, blockedBySubjectId: undefined, blockedByName: undefined }];
    await render(MembersPage);

    await expect.element(section()).toMatchTextContent("Stopped by a deleted member");
  });

  it("lets an owner let a person back in after a confirmation", async () => {
    await render(MembersPage);

    await browserPage.getByRole("button", { name: "Let Wren back in" }).click();
    const dialog = browserPage.getByRole("alertdialog");
    await expect.element(dialog).toMatchTextContent("Let Wren back in?");
    await expect
      .element(dialog)
      .toMatchTextContent("Wren gets back what each team gives them at this site.");
    expect(mocks.unblockTeamStaff).not.toHaveBeenCalled();

    await dialog.getByRole("button", { name: "Let back in" }).click();

    await vi.waitFor(() => expect(mocks.unblockTeamStaff).toHaveBeenCalledWith(wrenId));
    await expect
      .element(
        browserPage.getByText(
          "You let this person back in. Each team gives them what it gave before."
        )
      )
      .toBeVisible();
  });

  it("words a refusal to let a person back in", async () => {
    mocks.unblockTeamStaff.mockRejectedValue({
      status: 409,
      body: { message: "English detail", code: "caller_access_from_team" },
    });
    await render(MembersPage);

    await browserPage.getByRole("button", { name: "Let Wren back in" }).click();
    await browserPage.getByRole("alertdialog").getByRole("button", { name: "Let back in" }).click();

    await expect
      .element(browserPage.getByRole("alert"))
      .toMatchTextContent(
        "You have access to this site only through a team, so you cannot stop a person's access through teams or let them back in."
      );
  });

  it("lists the people the site stopped with no control, and does not speak as the owner, to a member who is not an owner", async () => {
    members = [
      member,
      caller([{ kind: MemberReasonKind.Direct, roles: [viewerRole], hasEnded: false }]),
    ];
    await render(MembersPage);

    await expect
      .element(browserPage.getByRole("heading", { name: "People this site stopped" }))
      .toBeVisible();
    const list = browserPage.getByRole("list", { name: "People this site stopped" });
    await expect.element(list).toMatchTextContent("Wren");
    await expect
      .element(
        browserPage.getByText(
          "These people cannot see this site through any team. Access they have directly on this site does not change."
        )
      )
      .toBeVisible();
    expect(
      browserPage.getByRole("heading", { name: "People you stopped" }).elements()
    ).toHaveLength(0);
    expect(browserPage.getByText("through you directly", { exact: false }).elements()).toHaveLength(
      0
    );
    expect(browserPage.getByRole("button", { name: "Let Wren back in" }).elements()).toHaveLength(
      0
    );
  });

  it("does not show the section when no one is stopped", async () => {
    staffBlocks = [];
    await render(MembersPage);

    await expect.element(browserPage.getByText("Alex", { exact: true })).toBeVisible();
    expect(
      browserPage.getByRole("heading", { name: "People you stopped" }).elements()
    ).toHaveLength(0);
  });
});

describe("members page deciding about a team and its staff", () => {
  const ownSubjectId = "55555555-5555-5555-5555-555555555555";
  const clinicId = "66666666-6666-6666-6666-666666666666";
  const nightsId = "88888888-8888-8888-8888-888888888888";
  const wrenId = "99999999-9999-9999-9999-999999999999";
  const ownerRole = { roleId: owner.id, name: "Owner", slug: "owner", permissions: ["*"] };
  const viewerRole = {
    roleId: viewer.id,
    name: "Viewer",
    slug: "viewer",
    permissions: ["glucose.read"],
  };
  const team = (teamId: string, teamName: string): TenantTeamAccess => ({
    teamId,
    teamName,
    roles: [{ id: viewer.id, name: "Viewer", slug: "viewer" }],
    limitTo24Hours: false,
    hasEnded: false,
    approvedByName: "Sam",
    givenAt: "2026-11-01T00:00:00Z",
    staffRule: "owner_approves",
    staff: [{ subjectId: wrenId, displayName: "Wren", status: "pending" }],
  });
  const caller = (reasons: TenantMemberDto["reasons"]): TenantMemberDto => ({
    ...member,
    id: "77777777-7777-7777-7777-777777777777",
    subjectId: ownSubjectId,
    name: "Casey",
    roles: [ownerRole],
    hasDirect: true,
    reasons,
  });
  const directOwner = { kind: MemberReasonKind.Direct, roles: [ownerRole], hasEnded: false };

  beforeEach(() => {
    vi.clearAllMocks();
    page.data.effectivePermissions = ["members.manage"];
    page.data.user = { subjectId: ownSubjectId };
    page.data.limitTo24Hours = false;
    lockedOut = [];
    pendingRequests = [];
    roles = [viewer, owner];
    teamAccess = [team(clinicId, "Clinic")];
    members = [member, caller([directOwner])];
  });

  afterEach(() => {
    teamAccess = [];
    roles = [viewer];
    page.url = new URL("http://localhost");
  });

  it("defines staff and lists a team's staff to every reader of the member list", async () => {
    page.data.effectivePermissions = ["members.invite"];
    await render(MembersPage);

    await expect
      .element(
        browserPage.getByText(
          "Staff are the people who work for a team. Approved staff can see this site through the team."
        )
      )
      .toBeVisible();
    await expect.element(browserPage.getByText("Waits for an owner's approval")).toBeVisible();
    expect(browserPage.getByRole("button", { name: "Approve Wren" }).elements()).toHaveLength(0);
  });

  it("gives an owner by a direct reason the controls for the team and its staff", async () => {
    await render(MembersPage);

    await expect.element(browserPage.getByRole("button", { name: "Approve Wren" })).toBeVisible();
    await expect
      .element(browserPage.getByText("Waits for your approval", { exact: true }))
      .toBeVisible();
    await expect
      .element(browserPage.getByRole("button", { name: "Change the access of Clinic" }))
      .toBeVisible();
    await expect
      .element(browserPage.getByRole("radio", { name: /I trust the whole team/ }))
      .toBeVisible();
  });

  it("gives no control to a member who manages members but is not an owner", async () => {
    members = [
      member,
      caller([{ kind: MemberReasonKind.Direct, roles: [viewerRole], hasEnded: false }]),
    ];
    await render(MembersPage);

    await expect.element(browserPage.getByText("Wren", { exact: true })).toBeVisible();
    expect(browserPage.getByRole("button", { name: "Approve Wren" }).elements()).toHaveLength(0);
    expect(
      browserPage.getByRole("button", { name: "Change the access of Clinic" }).elements()
    ).toHaveLength(0);
    expect(browserPage.getByRole("radio").elements()).toHaveLength(0);
  });

  it("gives no control to an owner whose direct reason has ended", async () => {
    members = [member, caller([{ ...directOwner, hasEnded: true }])];
    await render(MembersPage);

    await expect.element(browserPage.getByText("Wren", { exact: true })).toBeVisible();
    expect(browserPage.getByRole("button", { name: "Approve Wren" }).elements()).toHaveLength(0);
  });

  it("gives no control to a caller whose owner role comes only from a team's reason", async () => {
    members = [
      member,
      caller([
        { kind: MemberReasonKind.Team, teamId: clinicId, roles: [ownerRole], hasEnded: false },
      ]),
    ];
    await render(MembersPage);

    await expect.element(browserPage.getByText("Wren", { exact: true })).toBeVisible();
    expect(browserPage.getByRole("button", { name: "Approve Wren" }).elements()).toHaveLength(0);
  });

  it("gives no control to an owner without members.manage", async () => {
    page.data.effectivePermissions = ["members.invite"];
    await render(MembersPage);

    await expect.element(browserPage.getByText("Wren", { exact: true })).toBeVisible();
    expect(browserPage.getByRole("button", { name: "Approve Wren" }).elements()).toHaveLength(0);
  });

  it("offers the edit only the roles the API lets the caller give a team", async () => {
    roles = [
      { ...viewer, canGiveToTeam: true },
      { ...owner, canGiveToTeam: false },
    ];
    await render(MembersPage);

    await browserPage.getByRole("button", { name: "Change the access of Clinic" }).click();

    const form = browserPage.getByRole("form", { name: "Change the access of Clinic" });
    await expect.element(form.getByRole("checkbox", { name: "Viewer" })).toBeChecked();
    expect(form.getByRole("checkbox", { name: "Owner" }).elements()).toHaveLength(0);
  });

  it("keeps the edit's 24-hour limit on for a caller who reads only the last 24 hours", async () => {
    roles = [{ ...viewer, canGiveToTeam: true }];
    page.data.limitTo24Hours = true;
    await render(MembersPage);

    await browserPage.getByRole("button", { name: "Change the access of Clinic" }).click();

    const limit = browserPage.getByRole("checkbox", { name: "Only the last 24 hours" });
    await expect.element(limit).toBeChecked();
    await expect.element(limit).toBeDisabled();
  });

  it("scrolls to and focuses the team the page was opened for", async () => {
    const scrolled = vi.spyOn(Element.prototype, "scrollIntoView");
    teamAccess = [team(clinicId, "Clinic"), team(nightsId, "Nights")];
    page.url = new URL(`http://localhost/settings/members?team=${nightsId}`);
    await render(MembersPage);

    const linked = browserPage.getByRole("group", { name: "Nights" });
    await expect.element(linked).toHaveFocus();
    expect(scrolled.mock.contexts).toContain(linked.element());
    scrolled.mockRestore();
  });

  it("scrolls to and focuses a second team when a new link opens the same page", async () => {
    teamAccess = [team(clinicId, "Clinic"), team(nightsId, "Nights")];
    page.url = new URL(`http://localhost/settings/members?team=${clinicId}`);
    await render(MembersPage);
    await expect.element(browserPage.getByRole("group", { name: "Clinic" })).toHaveFocus();
    const scrolled = vi.spyOn(Element.prototype, "scrollIntoView");

    page.url = new URL(`http://localhost/settings/members?team=${nightsId}`);

    const linked = browserPage.getByRole("group", { name: "Nights" });
    await expect.element(linked).toHaveFocus();
    expect(scrolled.mock.contexts).toContain(linked.element());
    scrolled.mockRestore();
  });

  it("bounds the end of the edit by the caller's direct reason, not by a team reason that ends later", async () => {
    roles = [{ ...viewer, canGiveToTeam: true }];
    members = [
      member,
      {
        ...caller([
          { ...directOwner, accessEndsAt: accessEndInstant("2099-07-14") },
          { kind: MemberReasonKind.Team, teamId: nightsId, roles: [viewerRole], hasEnded: false },
        ]),
        accessEndsAt: undefined,
      },
    ];
    await render(MembersPage);

    await browserPage.getByRole("button", { name: "Change the access of Clinic" }).click();

    const form = browserPage.getByRole("form", { name: "Change the access of Clinic" });
    await expect
      .element(form.getByLabelText("Access ends", { exact: true }))
      .toHaveAttribute("max", "2099-07-14");
    await expect.element(form.getByRole("button", { name: "Save" })).toBeDisabled();
  });

  it("changes nothing when the page is opened for a team it does not list", async () => {
    const scrolled = vi.spyOn(Element.prototype, "scrollIntoView");
    page.url = new URL(
      "http://localhost/settings/members?team=00000000-0000-0000-0000-000000000000"
    );
    await render(MembersPage);

    const listed = browserPage.getByRole("group", { name: "Clinic" });
    await expect.element(listed).toBeVisible();
    await expect.element(listed).not.toHaveFocus();
    expect(scrolled).not.toHaveBeenCalled();
    scrolled.mockRestore();
  });

  it("approves through the page with the team and the staff member", async () => {
    mocks.approveTeamStaff.mockResolvedValue(undefined);
    await render(MembersPage);

    await browserPage.getByRole("button", { name: "Approve Wren" }).click();

    await expect.element(browserPage.getByText("Staff member approved.")).toBeVisible();
    expect(mocks.approveTeamStaff).toHaveBeenCalledWith({ teamId: clinicId, subjectId: wrenId });
  });
});

describe("a list that is not read", () => {
  beforeEach(() => {
    page.data = { effectivePermissions: ["*"] };
  });
  afterEach(() => {
    unread = undefined;
    reads = {};
    invites = [];
    pendingRequests = [];
    teamAccess = [];
    staffBlocks = [];
  });

  it("does not say that it is empty while it loads", async () => {
    unread = pendingQuery();
    await render(MembersPage);

    await expect
      .element(browserPage.getByRole("status", { name: "Loading" }).first())
      .toBeVisible();
    expect(document.body.textContent).not.toMatch(/No members|0 members|Members only/);
  });

  it("says that it could not be read after a failure", async () => {
    unread = remoteQueryError(new Error("no answer"));
    await render(MembersPage);

    await expect.element(browserPage.getByText("Could not load the members.")).toBeVisible();
    expect(document.body.textContent).not.toMatch(/No members|0 members|Members only/);
  });

  it.each([
    ["members", "Could not load the members.", () => (members = [member]), "Alex"],
    [
      "invites",
      "Could not load the pending invites.",
      () => (invites = [invite("Night nurse")]),
      "Night nurse",
    ],
    [
      "requests",
      "Could not load the pending requests.",
      () => (pendingRequests = [{ id: "r1", subjectName: "Robin" }]),
      "Pending requests",
    ],
    [
      "teams",
      "Could not load the teams that have access.",
      () => (teamAccess = [{ teamId: "t1", teamName: "Clinic", roles: [], staff: [] }]),
      "Clinic",
    ],
    [
      "blocks",
      "Could not load the people who are stopped.",
      () => (staffBlocks = [{ subjectId: "s1", displayName: "Wren" }]),
      "Wren",
    ],
  ])(
    "offers to read the %s again after a failure, and shows them",
    async (read, note, answer, shown) => {
      answer();
      const lists: Record<string, () => unknown> = {
        members: () => members,
        invites: () => invites,
        requests: () => pendingRequests,
        teams: () => teamAccess,
        blocks: () => staffBlocks,
      };
      let failed = true;
      reads = {
        [read]: remoteQuery(() => (failed ? undefined : lists[read]()), {
          error: () => (failed ? new Error("no answer") : undefined),
          refresh: () => {
            failed = false;
          },
        }),
      };
      await render(MembersPage);
      await expect.element(browserPage.getByText(note)).toBeVisible();

      await browserPage.getByRole("button", { name: "Try again" }).click();

      await expect.element(browserPage.getByText(shown, { exact: true }).first()).toBeVisible();
      expect(browserPage.getByText(note).elements()).toHaveLength(0);
    }
  );

  it("shows nothing for no pending invites", async () => {
    invites = [];
    await render(MembersPage);

    await expect
      .element(browserPage.getByRole("button", { name: "Create invite link" }))
      .toBeVisible();
    expect(document.body.textContent).not.toMatch(/ending invites/);
  });
});

describe("the roles while they are not read", () => {
  const unreadRoles = "Could not load the roles.";
  const locked = "You cannot change a role that gives more access than you have.";
  let failed: boolean;

  beforeEach(() => {
    vi.clearAllMocks();
    // This person sees no list of roles below, so only these places can say it.
    page.data = { effectivePermissions: ["members.manage", "members.invite"] };
    members = [member];
    pendingRequests = [{ id: "r1", subjectName: "Robin" }];
    failed = true;
    reads = {
      roles: remoteQuery(() => (failed ? undefined : roles), {
        error: () => (failed ? new Error("no answer") : undefined),
        refresh: () => void (failed = false),
      }),
    };
  });
  afterEach(() => {
    reads = {};
    pendingRequests = [];
  });

  const approve = () => browserPage.getByRole("button", { name: "Approve" });
  const viewerBox = () => browserPage.getByRole("checkbox", { name: "Viewer" });

  it("says nothing about the roles of a member, and offers them after a second read", async () => {
    pendingRequests = [];
    await expandMember();
    await expect.element(browserPage.getByText(unreadRoles)).toBeVisible();
    expect(browserPage.getByText(locked).elements()).toHaveLength(0);
    expect(viewerBox().elements()).toHaveLength(0);

    await browserPage.getByRole("button", { name: "Try again" }).click();

    await expect.element(viewerBox()).toBeChecked();
    await expect.element(viewerBox()).toBeEnabled();
    expect(browserPage.getByText(unreadRoles).elements()).toHaveLength(0);
  });

  it("keeps them, and what the person chose, when a later read fails", async () => {
    pendingRequests = [];
    reads = { roles: remoteQuery(() => roles, { error: () => new Error("no answer") }) };
    await expandMember();
    await viewerBox().click();

    await expect.element(viewerBox()).not.toBeChecked();
    expect(browserPage.getByText(unreadRoles).elements()).toHaveLength(0);
  });

  it("saves the rest of a member, and leaves the roles as they are", async () => {
    pendingRequests = [];
    mocks.updateMember.mockResolvedValue(undefined);
    await expandMember();
    await browserPage.getByText("Only last 24 hours").click();
    await browserPage.getByRole("button", { name: "Save" }).click();

    await expect.element(browserPage.getByText("Member updated successfully.")).toBeVisible();
    expectOneSave({ limitTo24Hours: true });
  });

  it("approves no request without them, and says so once for all requests", async () => {
    pendingRequests = [...pendingRequests, { id: "r2", subjectName: "Wren" }];
    await render(MembersPage);
    await expect.element(browserPage.getByText(unreadRoles)).toBeVisible();
    await expect.element(approve().first()).toBeDisabled();
    await expect.element(browserPage.getByRole("button", { name: "Deny" }).first()).toBeEnabled();

    await browserPage.getByRole("button", { name: "Try again" }).click();

    await expect.element(viewerBox().first()).toBeVisible();
    await expect.element(approve().first()).toBeEnabled();
  });

  it("says it in the card of a new invite, and offers them after a second read", async () => {
    pendingRequests = [];
    await render(MembersPage);
    await browserPage.getByRole("button", { name: "Create invite link" }).click();
    await expect.element(browserPage.getByText(unreadRoles)).toBeVisible();

    await browserPage.getByRole("button", { name: "Try again" }).click();

    await expect.element(viewerBox()).toBeVisible();
  });

  it("shows that they load in each place, and gives no reason", async () => {
    reads = { roles: pendingQuery() };
    await expandMember();
    await browserPage.getByRole("button", { name: "Create invite link" }).click();

    await expect
      .poll(() => browserPage.getByRole("status", { name: "Loading" }).elements())
      .toHaveLength(3);
    expect(browserPage.getByText(locked).elements()).toHaveLength(0);
    expect(browserPage.getByText(unreadRoles).elements()).toHaveLength(0);
  });
});

function invite(label: string): MemberInviteInfo {
  return { id: `invite-${label}`, label, isValid: true, expiresAt: "2099-01-01T00:00:00Z" };
}

describe("one row that is busy", () => {
  const kim: TenantMemberDto = {
    ...member,
    id: "33333333-3333-3333-3333-333333333334",
    subjectId: "44444444-4444-4444-4444-444444444445",
    name: "Kim",
  };
  const row = (name: string) => browserPage.getByRole("group", { name });
  const removeOf = (name: string) => row(name).getByRole("button", { name: "Remove member" });
  const spins = (name: string) => row(name).element().querySelector(".animate-spin") !== null;

  function held() {
    let answer!: { done: () => void; fail: (reason: unknown) => void };
    const call = new Promise<void>((done, fail) => (answer = { done, fail }));
    return { call, ...answer };
  }

  beforeEach(() => {
    vi.clearAllMocks();
    page.data = { effectivePermissions: ["*"] };
    members = [member, kim];
    invites = [];
  });

  async function save(name: string) {
    await row(name).getByRole("button", { name: "Edit" }).click();
    await row(name).getByText("Only last 24 hours").click();
    await row(name).getByRole("button", { name: "Save" }).click();
  }

  it("spins only the member who is saved, and leaves the other's editor open", async () => {
    const saving = held();
    mocks.updateMember.mockReturnValue(saving.call);
    await render(MembersPage);
    await save("Alex");

    await expect.element(removeOf("Alex")).toBeDisabled();
    await expect.element(removeOf("Kim")).toBeEnabled();
    expect([spins("Alex"), spins("Kim")]).toEqual([true, false]);

    await row("Kim").getByRole("button", { name: "Edit" }).click();
    saving.done();

    await expect.element(removeOf("Alex")).toBeEnabled();
    await expect.element(row("Kim").getByRole("button", { name: "Close" })).toBeVisible();
  });

  it("keeps the reason of a refused save on its member while another member is saved", async () => {
    const [alex, kims] = [held(), held()];
    mocks.updateMember.mockReturnValueOnce(alex.call).mockReturnValueOnce(kims.call);
    await render(MembersPage);
    await save("Alex");
    await row("Kim").getByRole("button", { name: "Edit" }).click();
    await row("Kim").getByText("Only last 24 hours").click();

    alex.fail(new Error("no answer"));

    const reason = row("Alex").getByRole("alert");
    await expect.element(reason).toMatchTextContent("Failed to update member. Try again.");
    expect(spins("Alex")).toBe(false);
    expect(row("Kim").getByRole("alert").elements()).toHaveLength(0);
    await expect.element(reason).not.toHaveFocus();

    await row("Kim").getByRole("button", { name: "Save" }).click();
    kims.done();
    await expect.element(browserPage.getByText("Member updated successfully.")).toBeVisible();
    await expect.element(reason).toBeVisible();

    await row("Alex").getByRole("button", { name: "Edit" }).click();
    await expect.element(reason).not.toBeInTheDocument();
  });

  it("shows the reason of a refused save in an editor that was closed and opened again", async () => {
    const saving = held();
    mocks.updateMember.mockReturnValue(saving.call);
    await render(MembersPage);
    await save("Alex");
    await row("Alex").getByRole("button", { name: "Close" }).click();
    await row("Alex").getByRole("button", { name: "Edit" }).click();

    saving.fail(new Error("no answer"));

    await expect.element(row("Alex").getByRole("alert")).toHaveFocus();
  });

  it.each([
    ["closed", false],
    ["open", true],
  ])("says once why a removal is refused, with the editor %s", async (_editor, editing) => {
    const removing = held();
    mocks.removeMember.mockReturnValue(removing.call);
    await render(MembersPage);
    const dialog = browserPage.getByRole("alertdialog");
    if (editing) await row("Alex").getByRole("button", { name: "Edit" }).click();
    await removeOf("Alex").click();
    await dialog.getByRole("button", { name: "Remove" }).click();
    await expect.element(dialog.getByRole("button", { name: "Remove" })).toBeDisabled();

    removing.fail(new Error("no answer"));

    const reason = "Failed to remove member. Try again.";
    await expect.element(dialog.getByRole("alert")).toMatchTextContent(reason);
    await expect.element(dialog.getByRole("alert")).toHaveFocus();
    expect(document.querySelectorAll('[role="alert"]')).toHaveLength(1);
    await dialog.getByRole("button", { name: "Cancel" }).click();
    await expect.element(removeOf("Alex")).toHaveFocus();
    await expect.element(row("Alex").getByRole("alert")).toMatchTextContent(reason);
    expect(spins("Alex")).toBe(false);
  });

  it("does not show the reason of a refused save in the removal dialog", async () => {
    mocks.updateMember.mockRejectedValue(new Error("no answer"));
    await render(MembersPage);
    await save("Alex");
    await expect.element(row("Alex").getByRole("alert")).toHaveFocus();

    await removeOf("Alex").click();

    const dialog = browserPage.getByRole("alertdialog");
    await expect.element(dialog).toBeVisible();
    expect(dialog.getByRole("alert").elements()).toHaveLength(0);
  });

  it("returns the focus to the member when the dialog is closed before the refusal", async () => {
    const removing = held();
    mocks.removeMember.mockReturnValue(removing.call);
    await render(MembersPage);
    const dialog = browserPage.getByRole("alertdialog");
    await removeOf("Alex").click();
    await dialog.getByRole("button", { name: "Remove" }).click();
    await dialog.getByRole("button", { name: "Cancel" }).click();
    await expect.element(removeOf("Alex")).toHaveFocus();

    removing.fail(new Error("no answer"));

    await expect.element(row("Alex").getByRole("alert")).toBeVisible();
    await expect.element(removeOf("Alex")).toHaveFocus();
  });

  it("keeps the reason of a refused revocation on its invite", async () => {
    invites = [invite("Night nurse"), invite("Day nurse")];
    const [night, day] = [held(), held()];
    mocks.revokeInvite.mockReturnValueOnce(night.call).mockReturnValueOnce(day.call);
    await render(MembersPage);
    const revoke = row("Night nurse").getByRole("button", { name: "Revoke Night nurse" });
    await revoke.click();
    await row("Day nurse").getByRole("button", { name: "Revoke Day nurse" }).click();

    night.fail(new Error("no answer"));
    await expect.element(row("Night nurse").getByRole("alert")).toBeVisible();
    day.done();

    await expect.element(browserPage.getByText("Invite revoked successfully.")).toBeVisible();
    await expect
      .element(row("Night nurse").getByRole("alert"))
      .toMatchTextContent("Failed to revoke invite. Try again.");
    expect(row("Day nurse").getByRole("alert").elements()).toHaveLength(0);
    expect(spins("Night nurse")).toBe(false);
  });

  it("spins only the member who is removed", async () => {
    const removing = held();
    mocks.removeMember.mockReturnValue(removing.call);
    await render(MembersPage);
    await removeOf("Alex").click();
    await browserPage.getByRole("alertdialog").getByRole("button", { name: "Remove" }).click();

    await expect.poll(() => [spins("Alex"), spins("Kim")]).toEqual([true, false]);

    removing.done();
    await expect.poll(() => spins("Alex")).toBe(false);
  });

  it("spins only the invites that are revoked", async () => {
    invites = [invite("Night nurse"), invite("Day nurse"), invite("Aunt")];
    const [night, day] = [held(), held()];
    mocks.revokeInvite.mockReturnValueOnce(night.call).mockReturnValueOnce(day.call);
    await render(MembersPage);
    await row("Night nurse").getByRole("button", { name: "Revoke Night nurse" }).click();
    await row("Day nurse").getByRole("button", { name: "Revoke Day nurse" }).click();

    const spinning = () => ["Night nurse", "Day nurse", "Aunt"].map(spins);
    await expect.poll(spinning).toEqual([true, true, false]);

    night.done();
    await expect.poll(spinning).toEqual([false, true, false]);
  });
});
