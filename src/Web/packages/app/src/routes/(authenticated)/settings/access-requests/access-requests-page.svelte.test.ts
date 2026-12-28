import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { error } from "@sveltejs/kit";
import type { TenantRoleDto } from "@nocturne/api-client";
import { followerRole, followerWords } from "#lib/test-stubs/follower-role.js";
import { pendingQuery, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

const mocks = vi.hoisted(() => ({ approve: vi.fn() }));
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

const requests = [
  { subjectId: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", name: "Sam" },
  { subjectId: "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", name: "Jo" },
];

vi.mock("#lib/api/generated/accessRequests.generated.remote.js", () => ({
  getPendingRequests: () => unread ?? remoteQuery(() => requests),
  approve: mocks.approve,
  deny: () => Promise.resolve(),
}));
vi.mock("#lib/api/generated/roles.generated.remote.js", () => ({
  getRoles: () => remoteQuery(() => [owner, viewer, followerRole]),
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
    mocks.approve.mockResolvedValue(undefined);
  });

  it("offers only the roles the approver can grant", async () => {
    await render(AccessRequestsPage);

    await expect.element(page.getByRole("checkbox", { name: "Viewer" }).first()).toBeVisible();
    expect(page.getByRole("checkbox", { name: "Owner" }).elements()).toHaveLength(0);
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
