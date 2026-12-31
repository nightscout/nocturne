import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { error } from "@sveltejs/kit";
import { page as pageState } from "$app/state";
import type { AccessRequestDto, TenantRoleDto } from "@nocturne/api-client";
import { followerRole, followerWords } from "#lib/test-stubs/follower-role.js";
import { pendingQuery, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

const mocks = vi.hoisted(() => ({ approve: vi.fn() }));
const roles = vi.hoisted(() => ({
  read: true,
  error: undefined as unknown,
  refresh: vi.fn(),
  asked: vi.fn(),
}));
let unread: unknown;

const viewer: TenantRoleDto = {
  id: "22222222-2222-2222-2222-222222222222",
  name: "Viewer",
  slug: "viewer",
  permissions: ["glucose.read"],
  canGrant: true,
};

/** `GET /roles` as an Administrator reads it: Owner is listed but not grantable. */
const owner: TenantRoleDto = {
  id: "11111111-1111-1111-1111-111111111111",
  name: "Owner",
  slug: "owner",
  permissions: ["*"],
  canGrant: false,
};

const requests: AccessRequestDto[] = [
  {
    subjectId: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
    name: "Sam",
    siteName: "Home",
    canApproveHere: true,
  },
  {
    subjectId: "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
    name: "Jo",
    siteName: "Home",
    canApproveHere: true,
  },
];

vi.mock("#lib/api/generated/accessRequests.generated.remote.js", () => ({
  getPendingRequests: () => unread ?? remoteQuery(() => requests),
  approve: mocks.approve,
  deny: () => Promise.resolve(),
}));
vi.mock("#lib/api/generated/roles.generated.remote.js", () => ({
  getRoles: () => {
    roles.asked();
    return remoteQuery(() => (roles.read ? [owner, viewer, followerRole] : undefined), {
      error: () => roles.error,
      refresh: roles.refresh,
    });
  },
}));

import AccessRequestsPage from "./+page.svelte";

async function approveSamAsViewer() {
  await render(AccessRequestsPage);
  await page.getByText("Viewer", { exact: true }).first().click();
  await page.getByRole("button", { name: "Approve" }).first().click();
}

describe("access requests approval", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    Object.assign(roles, { read: true, error: undefined });
    pageState.data = { effectivePermissions: ["*"] };
    requests[1] = { ...requests[1], siteName: "Home", canApproveHere: true };
    mocks.approve.mockResolvedValue(undefined);
  });

  it("offers only the roles the approver can grant", async () => {
    await render(AccessRequestsPage);

    await expect.element(page.getByRole("checkbox", { name: "Viewer" }).first()).toBeVisible();
    expect(page.getByRole("checkbox", { name: "Owner" }).elements()).toHaveLength(0);
  });

  it("says once that the roles did not load, and offers them after a retry", async () => {
    Object.assign(roles, { read: false, error: new Error("no answer") });
    roles.refresh.mockImplementationOnce(async () => {
      Object.assign(roles, { read: true, error: undefined });
    });
    await render(AccessRequestsPage);

    await expect.element(page.getByText("Could not load the roles.")).toBeVisible();
    expect(page.getByText("Could not load the roles.").elements()).toHaveLength(1);
    expect(page.getByText("Roles", { exact: true }).elements()).toHaveLength(0);
    expect(page.getByRole("button", { name: "Deny" }).elements()).toHaveLength(2);
    await page.getByRole("button", { name: "Try again" }).click();

    await expect.element(page.getByRole("checkbox", { name: "Viewer" }).first()).toBeVisible();
    expect(page.getByText("Could not load the roles.").elements()).toHaveLength(0);
  });

  it("keeps the roles that it has when a later read of them fails", async () => {
    roles.error = new Error("no answer");
    await render(AccessRequestsPage);

    await expect.element(page.getByRole("checkbox", { name: "Viewer" }).first()).toBeVisible();
    expect(page.getByText("Could not load the roles.").elements()).toHaveLength(0);
  });

  it("approves with a direct permission alone while the roles are not read", async () => {
    Object.assign(roles, { read: false, error: new Error("no answer") });
    await render(AccessRequestsPage);

    const approve = page.getByRole("button", { name: "Approve" }).first();
    await expect.element(approve).toBeDisabled();
    await page.getByRole("button", { name: "Direct permissions (optional)" }).first().click();
    await page.getByRole("button", { name: "No access", exact: true }).first().click();
    await page.getByRole("option", { name: "Read", exact: true }).click();
    await approve.click();

    await vi.waitFor(() => expect(mocks.approve).toHaveBeenCalledOnce());
    const { request } = mocks.approve.mock.calls[0]![0];
    expect(request.roleIds).toBeUndefined();
    expect(request.directPermissions.length).toBeGreaterThan(0);
  });

  it("does not read the roles for a viewer who may not, and says why there are none", async () => {
    pageState.data = { effectivePermissions: ["glucose.read", "reports.read"] };
    await render(AccessRequestsPage);

    await expect.element(page.getByText(/does not let you see its roles/)).toBeVisible();
    expect(roles.asked).not.toHaveBeenCalled();
    expect(page.getByRole("button", { name: "Try again" }).elements()).toHaveLength(0);
    expect(page.getByRole("status", { name: "Loading" }).elements()).toHaveLength(0);
  });

  it("says that the roles load", async () => {
    roles.read = false;
    await render(AccessRequestsPage);

    await expect.element(page.getByText("Sam")).toBeVisible();
    await expect.element(page.getByRole("status", { name: "Loading" })).toBeVisible();
  });

  it("does not speak of the roles when no request can be approved here", async () => {
    Object.assign(roles, { read: false, error: new Error("no answer") });
    const here = requests.map((r) => ({ ...r }));
    requests.forEach((r) => (r.canApproveHere = false));
    try {
      await render(AccessRequestsPage);

      await expect.element(page.getByText("Sam")).toBeVisible();
      expect(page.getByText("Could not load the roles.").elements()).toHaveLength(0);
    } finally {
      requests.splice(0, requests.length, ...here);
    }
  });

  it("says what a Follower can see and do, beside its box", async () => {
    await render(AccessRequestsPage);

    await expect
      .element(page.getByRole("checkbox", { name: "Follower" }).first())
      .toHaveAccessibleDescription(followerWords);
    await expect
      .element(page.getByRole("checkbox", { name: "Viewer" }).first())
      .not.toHaveAccessibleDescription();
  });

  it("stands the roles in one column on a phone, and in two on a wide page", async () => {
    const left = (name: string) =>
      page.getByRole("checkbox", { name }).first().element().getBoundingClientRect().left;

    await page.viewport(390, 844);
    await render(AccessRequestsPage);
    await expect.element(page.getByRole("checkbox", { name: "Follower" }).first()).toBeVisible();
    expect(left("Follower")).toBe(left("Viewer"));

    await page.viewport(1440, 900);
    await expect.poll(() => left("Follower")).toBeGreaterThan(left("Viewer"));
  });

  it("shows the site of a request, and only denies one of a different site", async () => {
    requests[1].canApproveHere = false;
    await render(AccessRequestsPage);

    await expect.element(page.getByText("Site: Home").first()).toBeVisible();
    await expect.element(page.getByText(/made on a different site/)).toBeVisible();
    expect(page.getByRole("button", { name: "Approve" }).elements()).toHaveLength(1);
    expect(page.getByRole("button", { name: "Deny" }).elements()).toHaveLength(2);
  });

  it("says that the person must request access again when the site of a request is not known", async () => {
    requests[1] = { ...requests[1], siteName: undefined, canApproveHere: false };
    await render(AccessRequestsPage);

    await expect.element(page.getByText(/does not know the site of this request/)).toBeVisible();
    expect(page.getByText(/made on a different site/).elements()).toHaveLength(0);
  });

  it("approves with the chosen role and reports success", async () => {
    await approveSamAsViewer();

    await expect.element(page.getByText("Access request approved.")).toBeVisible();
    expect(mocks.approve).toHaveBeenCalledWith({
      subjectId: requests[0].subjectId,
      request: { roleIds: [viewer.id], directPermissions: undefined, limitTo24Hours: false },
    });
  });

  it("shows a refused approval once, on the request it belongs to", async () => {
    mocks.approve.mockImplementation(async () =>
      error(400, "'statistics.read' is not a known permission.")
    );

    await approveSamAsViewer();

    const alerts = page.getByRole("alert");
    await expect.element(alerts).toMatchTextContent("'statistics.read' is not a known permission.");
    expect(alerts.elements()).toHaveLength(1);

    const alert = alerts.element();
    const follows = (a: Element, b: Element) =>
      (a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0;
    expect(follows(page.getByText("Sam", { exact: true }).element(), alert)).toBe(true);
    expect(follows(alert, page.getByText("Jo", { exact: true }).element())).toBe(true);
    expect(page.getByText("Access request approved.").elements()).toHaveLength(0);
  });
});

describe("a list that is not read", () => {
  afterEach(() => {
    unread = undefined;
  });

  it("does not say that it is empty while it loads", async () => {
    unread = pendingQuery();
    await render(AccessRequestsPage);

    await expect.element(page.getByRole("status", { name: "Loading" }).first()).toBeVisible();
    expect(page.getByText("No pending access requests").elements()).toHaveLength(0);
  });

  it("says that it could not be read after a failure", async () => {
    unread = remoteQueryError(new Error("no answer"));
    await render(AccessRequestsPage);

    await expect
      .element(page.getByText("Could not load the access requests. Reload the page to try again."))
      .toBeVisible();
    expect(page.getByText("No pending access requests").elements()).toHaveLength(0);
  });
});
