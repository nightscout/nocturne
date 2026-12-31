import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { error } from "@sveltejs/kit";
import type { AccessRequestDto, AccessRequestGrantOptions } from "@nocturne/api-client";
import { followerRole, followerWords } from "#lib/test-stubs/follower-role.js";
import { pendingQuery, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

const mocks = vi.hoisted(() => ({ approve: vi.fn(), getGrantOptions: vi.fn(), getSites: vi.fn() }));
let unread: unknown;

const HOME = "33333333-3333-3333-3333-333333333333";
const OTHER = "44444444-4444-4444-4444-444444444444";
const viewer = { id: "22222222-2222-2222-2222-222222222222", name: "Viewer", canGrant: true };
const owner = { id: "11111111-1111-1111-1111-111111111111", name: "Owner", canGrant: false };

const requests: AccessRequestDto[] = [];
let options: AccessRequestGrantOptions;

vi.mock("#lib/api/generated/accessRequests.generated.remote.js", () => ({
  getPendingRequests: () => unread ?? remoteQuery(() => requests),
  getGrantOptions: (arg: unknown) => {
    mocks.getGrantOptions(arg);
    return remoteQuery(() => options);
  },
  approve: mocks.approve,
  deny: () => Promise.resolve(),
}));
vi.mock("#lib/api/generated/tenants.generated.remote.js", () => ({
  getAll: () => {
    mocks.getSites();
    return remoteQuery(() => [
      { id: HOME, slug: "home", displayName: "Home" },
      { id: OTHER, slug: "other", displayName: "Other site" },
    ]);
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
    requests.splice(
      0,
      requests.length,
      {
        subjectId: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
        name: "Sam",
        siteId: HOME,
        siteName: "Home",
        siteSlug: "home",
      },
      {
        subjectId: "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
        name: "Jo",
        siteId: OTHER,
        siteName: "Other site",
        siteSlug: "other",
      }
    );
    options = {
      roles: [owner, viewer, followerRole],
      refusedPermissions: [],
      dataOnly: false,
      limitedTo24Hours: false,
    };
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

  it("names the site of each request, and reads the roles of that site", async () => {
    await render(AccessRequestsPage);

    await expect.element(page.getByText("Request for the site Home (home)")).toBeVisible();
    await expect.element(page.getByText("Request for the site Other site (other)")).toBeVisible();
    for (const { subjectId } of requests) {
      expect(mocks.getGrantOptions).toHaveBeenCalledWith({ subjectId, tenantId: undefined });
    }
    expect(mocks.getSites).not.toHaveBeenCalled();
  });

  it("asks for a site when the request has none, then offers its roles and sends it", async () => {
    requests.splice(1, 1);
    requests[0] = { ...requests[0], siteId: undefined, siteName: undefined };
    await render(AccessRequestsPage);

    await expect.element(page.getByText(/does not know the site of this request/)).toBeVisible();
    expect(mocks.getGrantOptions).not.toHaveBeenCalled();
    await expect.element(page.getByRole("button", { name: "Approve" })).toBeDisabled();

    await page.getByLabelText("Site", { exact: true }).click();
    await page.getByRole("option", { name: /Other site/ }).click();
    await page.getByText("Viewer", { exact: true }).click();
    await page.getByRole("button", { name: "Approve" }).click();

    await vi.waitFor(() =>
      expect(mocks.approve).toHaveBeenCalledWith({
        subjectId: requests[0].subjectId,
        request: {
          roleIds: [viewer.id],
          directPermissions: undefined,
          limitTo24Hours: false,
          tenantId: OTHER,
        },
      })
    );
    expect(mocks.getGrantOptions).toHaveBeenCalledWith({
      subjectId: requests[0].subjectId,
      tenantId: OTHER,
    });
  });

  it("drops the chosen roles when another site is selected", async () => {
    requests.splice(1, 1);
    requests[0] = { ...requests[0], siteId: undefined, siteName: undefined };
    await render(AccessRequestsPage);

    const site = page.getByLabelText("Site", { exact: true });
    await site.click();
    await page.getByRole("option", { name: /Other site/ }).click();
    await page.getByText("Viewer", { exact: true }).click();
    await expect.element(page.getByRole("button", { name: "Approve" })).toBeEnabled();
    await site.click();
    await page.getByRole("option", { name: /Home/ }).click();

    await expect.element(page.getByRole("button", { name: "Approve" })).toBeDisabled();
  });

  it("says why only data can be given, and that the 24-hour limit cannot be lifted", async () => {
    requests.splice(1, 1);
    options = { ...options, dataOnly: true, limitedTo24Hours: true };
    await render(AccessRequestsPage);

    await expect.element(page.getByText(/you can give access to its data only/)).toBeVisible();
    const limit = page.getByRole("checkbox", { name: "Only last 24 hours" });
    await expect.element(limit).toBeChecked();
    await expect.element(limit).toBeDisabled();
  });

  it("approves with the chosen role and reports success", async () => {
    await approveSamAsViewer();

    await expect.element(page.getByText("Access request approved.")).toBeVisible();
    expect(mocks.approve).toHaveBeenCalledWith({
      subjectId: requests[0].subjectId,
      request: {
        roleIds: [viewer.id],
        directPermissions: undefined,
        limitTo24Hours: false,
        tenantId: undefined,
      },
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
