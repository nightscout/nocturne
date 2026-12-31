import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage } from "vitest/browser";
import { page } from "$app/state";
import { pendingQuery, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

let settings: unknown;
let requests: unknown;

vi.mock("#lib/api/generated/membershipRequests.generated.remote.js", () => ({
  getMembershipRequestSettings: () => settings,
  getPendingRequests: () => requests,
  setMembershipRequestSettings: vi.fn(),
}));

import MembershipRequestsCard from "./MembershipRequestsCard.svelte";

const toggle = browserPage.getByRole("switch", { name: "Membership requests" });

describe("MembershipRequestsCard", () => {
  beforeEach(() => {
    page.data = { effectivePermissions: ["*"] };
    settings = remoteQuery(() => ({ allowRequests: true }));
    requests = remoteQuery(() => [{ id: "r1" }]);
  });

  it("says how many requests wait", async () => {
    await render(MembershipRequestsCard);

    await expect.element(toggle).toBeChecked();
    await expect.element(browserPage.getByText("1 pending right now.")).toBeVisible();
  });

  it("states no number when the requests did not load", async () => {
    requests = remoteQueryError(new Error("no answer"));
    await render(MembershipRequestsCard);

    await expect.element(toggle).toBeChecked();
    expect(document.body.textContent).not.toContain("pending right now");
  });

  it("does not show the setting as off while it loads", async () => {
    settings = pendingQuery();
    await render(MembershipRequestsCard);

    await expect
      .element(browserPage.getByRole("heading", { name: "Membership requests" }))
      .toBeVisible();
    expect(toggle.elements()).toHaveLength(0);
  });

  it("offers to read the setting again after a failure", async () => {
    let failed = true;
    settings = remoteQuery(() => (failed ? undefined : { allowRequests: false }), {
      error: () => (failed ? new Error("no answer") : undefined),
      refresh: () => {
        failed = false;
      },
    });
    await render(MembershipRequestsCard);
    expect(toggle.elements()).toHaveLength(0);

    await browserPage.getByRole("button", { name: "Try again" }).click();

    await expect.element(toggle).not.toBeChecked();
  });
});
