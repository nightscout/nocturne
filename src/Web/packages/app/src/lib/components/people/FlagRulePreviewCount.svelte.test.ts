import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { flushSync } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  FlagRuleComparison,
  NotificationUrgency,
  type FlagRuleRequest,
} from "@nocturne/api-client";
import { RULES_PENDING_REREAD_MS } from "./rules-pending.js";

const state = vi.hoisted(() => ({
  preview: { flagged: 0, checked: 0, pending: 0, cannotCheck: 0 },
  refreshes: 0,
}));

vi.mock("#lib/api/generated/flagRules.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    previewFlagRule: () =>
      remoteQuery(() => state.preview, {
        refresh: async () => {
          state.refreshes++;
        },
      }),
  };
});

import FlagRulePreviewCount from "./FlagRulePreviewCount.svelte";

const request: FlagRuleRequest = {
  dataset: "glucose_statistics",
  field: "timeBelow",
  days: 14,
  comparison: FlagRuleComparison.Above,
  value: 4,
  level: NotificationUrgency.Warn,
};

function setHidden(hidden: boolean) {
  Object.defineProperty(document, "hidden", { configurable: true, get: () => hidden });
  document.dispatchEvent(new Event("visibilitychange"));
}

async function settle() {
  flushSync();
  await vi.advanceTimersByTimeAsync(400);
  flushSync();
}

describe("FlagRulePreviewCount", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    state.preview = { flagged: 0, checked: 0, pending: 0, cannotCheck: 0 };
    state.refreshes = 0;
  });

  afterEach(() => {
    vi.useRealTimers();
    setHidden(false);
  });

  it("keeps its live region in place, empty, before there is a draft to count", async () => {
    await render(FlagRulePreviewCount, { props: { request: null, teamId: null } });
    await settle();

    const region = page.getByTestId("flag-rule-preview-count");
    await expect.element(region).toBeInTheDocument();
    await expect.element(region).toHaveAttribute("aria-live", "polite");
    await expect.element(region).toMatchTextContent("");
  });

  it("says no people are in scope when there is nobody to check", async () => {
    await render(FlagRulePreviewCount, { props: { request, teamId: null } });
    await settle();

    await expect
      .element(page.getByTestId("flag-rule-preview-count"))
      .toMatchTextContent("You follow no people.");
  });

  it("says a team follows no people the viewer can see", async () => {
    await render(FlagRulePreviewCount, {
      props: { request, teamId: "0193b6a0-0000-7000-8000-0000000000b1" },
    });
    await settle();

    await expect
      .element(page.getByTestId("flag-rule-preview-count"))
      .toMatchTextContent("This team follows no people that you can see.");
  });

  it("says the rule cannot be checked for anyone when everyone in scope is out of reach", async () => {
    state.preview = { flagged: 0, checked: 0, pending: 0, cannotCheck: 2 };
    await render(FlagRulePreviewCount, { props: { request, teamId: null } });
    await settle();

    await expect
      .element(page.getByTestId("flag-rule-preview-count"))
      .toMatchTextContent("This rule cannot be checked for any of these people.");
  });

  it("keeps the loading line out of the live region", async () => {
    state.preview = { flagged: 1, checked: 2, pending: 3, cannotCheck: 0 };
    await render(FlagRulePreviewCount, { props: { request, teamId: null } });
    await settle();

    await expect
      .element(page.getByTestId("flag-rule-preview-count"))
      .toMatchTextContent("This rule flags 1 of 2 people.");
    await expect
      .element(page.getByTestId("flag-rule-preview"))
      .toMatchTextContent("The data of 3 more people is loading.");
    expect(page.getByTestId("flag-rule-preview-count").element().textContent).not.toContain(
      "loading"
    );
  });

  it("counts again while some data is loading, at most six times, then says the count is not complete", async () => {
    state.preview = { flagged: 1, checked: 2, pending: 3, cannotCheck: 0 };
    await render(FlagRulePreviewCount, { props: { request, teamId: null } });
    await settle();

    await vi.advanceTimersByTimeAsync(RULES_PENDING_REREAD_MS - 1);
    expect(state.refreshes).toBe(0);
    await vi.advanceTimersByTimeAsync(1);
    expect(state.refreshes).toBe(1);

    for (let i = 0; i < 10; i++) {
      flushSync();
      await vi.advanceTimersByTimeAsync(RULES_PENDING_REREAD_MS);
    }
    flushSync();

    expect(state.refreshes).toBe(6);
    await expect
      .element(page.getByTestId("flag-rule-preview"))
      .toMatchTextContent("The count is not complete. The data of 3 more people did not load.");
  });

  it("does not count again while the page is hidden", async () => {
    state.preview = { flagged: 1, checked: 2, pending: 3, cannotCheck: 0 };
    await render(FlagRulePreviewCount, { props: { request, teamId: null } });
    await settle();

    setHidden(true);
    flushSync();
    await vi.advanceTimersByTimeAsync(RULES_PENDING_REREAD_MS * 3);
    expect(state.refreshes).toBe(0);

    setHidden(false);
    flushSync();
    await vi.advanceTimersByTimeAsync(RULES_PENDING_REREAD_MS);
    expect(state.refreshes).toBe(1);
  });

  it("does not count again once no one is pending", async () => {
    state.preview = { flagged: 1, checked: 2, pending: 0, cannotCheck: 0 };
    await render(FlagRulePreviewCount, { props: { request, teamId: null } });
    await settle();

    await vi.advanceTimersByTimeAsync(RULES_PENDING_REREAD_MS * 4);

    expect(state.refreshes).toBe(0);
  });
});
