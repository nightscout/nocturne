import { render } from "vitest-browser-svelte";
import { cdp, page } from "vitest/browser";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { answerRemotes, answers, refreshedBy, sent } from "#lib/test-stubs/kit-remote.js";

vi.mock(
  "../../../../node_modules/@sveltejs/kit/src/runtime/client/client.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).router
);
vi.mock(
  "../../../../node_modules/@sveltejs/kit/src/runtime/app/state/client.svelte.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).state
);
vi.mock(
  "../../../../node_modules/@sveltejs/kit/src/runtime/app/paths/client.js",
  async () => (await import("#lib/test-stubs/kit-client.js")).paths
);
vi.mock("#lib/api/generated/membershipRequests.generated.remote.js", async () =>
  (await import("#lib/test-stubs/kit-remote.js")).remoteModule({
    queries: ["getMembershipRequestSettings", "getPendingRequests"],
    commands: ["setMembershipRequestSettings"],
  })
);

import MembershipRequestsCard from "./MembershipRequestsCard.svelte";

let remotes: ReturnType<typeof answerRemotes>;

beforeEach(() => {
  remotes = answerRemotes();
  pageState.data = { effectivePermissions: ["*"] };
  answers.getMembershipRequestSettings = { allowRequests: false };
  answers.getPendingRequests = [];
  refreshedBy.setMembershipRequestSettings = ["getMembershipRequestSettings"];
});
afterEach(() => {
  remotes.stop();
  delete refreshedBy.setMembershipRequestSettings;
});

it.each([true, false])(
  "shows what the server stored (%s) after the switch covered the setting with its own value",
  async (stored) => {
    let answer = () => {};
    answers.setMembershipRequestSettings = new Promise<void>((resolve) => (answer = resolve));
    await render(MembershipRequestsCard);
    const toggle = page.getByRole("switch", { name: "Membership requests" });
    await expect.element(toggle).not.toBeChecked();

    await toggle.click();
    await expect.element(toggle).toBeChecked();
    await expect.element(toggle).toBeDisabled();
    await cdp().send("HeapProfiler.collectGarbage");
    answers.getMembershipRequestSettings = { allowRequests: stored };
    answer();

    await expect.element(toggle).toBeEnabled();
    await expect.element(toggle).toHaveAttribute("aria-checked", String(stored));
    expect(sent.filter((name) => name === "getMembershipRequestSettings")).toHaveLength(1);
    expect(remotes.errors).toEqual([]);
  }
);
