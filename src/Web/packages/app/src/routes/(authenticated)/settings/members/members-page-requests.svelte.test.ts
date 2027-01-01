import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage } from "vitest/browser";
import { page } from "$app/state";
import type { TenantMemberDto } from "@nocturne/api-client";
import { answerRemotes, answers, sent } from "#lib/test-stubs/kit-remote.js";

const remotes = vi.hoisted(
  () => async (queries: string[], commands: string[]) =>
    (await import("#lib/test-stubs/kit-remote.js")).remoteModule({ queries, commands })
);

vi.mock(
  "../../../../../node_modules/@sveltejs/kit/src/runtime/client/client.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).router
);
vi.mock(
  "../../../../../node_modules/@sveltejs/kit/src/runtime/app/state/client.svelte.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).state
);
vi.mock(
  "../../../../../node_modules/@sveltejs/kit/src/runtime/app/paths/client.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).paths
);
vi.mock("#lib/api/generated/memberInvites.generated.remote.js", () =>
  remotes(
    ["getMembers", "listInvites", "getTeamAccess", "getTeamStaffBlocks"],
    [
      "approveTeamStaff",
      "blockTeamStaff",
      "createInvite",
      "declineTeamStaff",
      "editTeamAccess",
      "removeMember",
      "revokeInvite",
      "setTeamStaffRule",
      "stopTeamAccess",
      "unblockTeamStaff",
      "updateMember",
    ]
  )
);
vi.mock("#lib/api/generated/roles.generated.remote.js", () => remotes(["getRoles"], []));
vi.mock("#lib/api/generated/shareLinks.generated.remote.js", () => remotes(["getShareLink"], []));
vi.mock("#lib/api/generated/membershipRequests.generated.remote.js", () =>
  remotes(["getPendingRequests"], ["approveRequest", "denyRequest"])
);
vi.mock("#lib/api/generated/memberRecoveries.generated.remote.js", () =>
  remotes(["getLockedOutMembers"], ["issueRecoveryCode"])
);
vi.mock("@nocturne/coach", () => ({ coachmark: () => () => {} }));
vi.mock("#lib/components/members/PublicAccessCard.svelte", () => ({ default: () => {} }));
vi.mock("#lib/components/members/MembershipRequestsCard.svelte", () => ({ default: () => {} }));
vi.mock("#lib/components/members/GuestLinksSection.svelte", () => ({ default: () => {} }));
vi.mock("#lib/components/members/WrappedLinksSection.svelte", () => ({ default: () => {} }));
vi.mock("#lib/components/members/RolesSection.svelte", () => ({ default: () => {} }));

import MembersPage from "./+page.svelte";

const member: TenantMemberDto = {
  id: "11111111-1111-1111-1111-111111111111",
  subjectId: "22222222-2222-2222-2222-222222222222",
  name: "Casey",
  roles: [],
};

describe("members page requests", () => {
  let answering: ReturnType<typeof answerRemotes>;

  beforeEach(() => {
    answering = answerRemotes();
    page.data = { user: { subjectId: "55555555-5555-5555-5555-555555555555" } };
    Object.assign(answers, {
      getMembers: [member],
      listInvites: [],
      getTeamAccess: [],
      getTeamStaffBlocks: [],
      getRoles: [],
      getShareLink: null,
      getPendingRequests: [],
      getLockedOutMembers: [],
    });
  });
  afterEach(() => answering.stop());

  it("asks for the rest of the page while the members have not answered", async () => {
    page.data.effectivePermissions = ["*"];
    answers.getMembers = new Promise(() => {});
    await render(MembersPage);

    await expect
      .poll(() => [...sent].sort())
      .toEqual([
        "getLockedOutMembers",
        "getMembers",
        "getPendingRequests",
        "getShareLink",
        "getTeamAccess",
        "getTeamStaffBlocks",
        "listInvites",
      ]);
  });

  it("asks for the roles when a person opens the editor of a member", async () => {
    page.data.effectivePermissions = ["members.manage"];
    await render(MembersPage);
    await expect.element(browserPage.getByText("Casey")).toBeVisible();
    expect(sent).not.toContain("getRoles");

    await browserPage.getByRole("button", { name: "Edit" }).click();

    await expect.poll(() => sent).toContain("getRoles");
  });
});
