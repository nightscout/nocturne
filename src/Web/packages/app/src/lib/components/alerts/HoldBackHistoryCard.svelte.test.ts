import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { AlertHoldBackHistoryResponse } from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";

const api = vi.hoisted(() => ({
  answer: {} as AlertHoldBackHistoryResponse,
  asked: [] as unknown[],
}));

vi.mock("#lib/api/generated/alerts.generated.remote.js", () => ({
  getHoldBacks: (request: unknown) => {
    api.asked.push(request);
    return remoteQuery(() => api.answer);
  },
}));

import HoldBackHistoryCard from "./HoldBackHistoryCard.svelte";

describe("HoldBackHistoryCard", () => {
  beforeEach(() => {
    api.asked = [];
  });

  it("shows which rule was held back, by which alert, and for how long", async () => {
    api.answer = {
      totalCount: 2,
      totalPages: 1,
      items: [
        {
          id: "2",
          ruleName: "Low backup",
          heldBackByName: "Fast fall",
          startedAt: "2026-01-05T14:00:00Z",
        },
        {
          id: "1",
          ruleName: "Low backup",
          heldBackByName: "Low",
          startedAt: "2026-01-05T12:00:00Z",
          endedAt: "2026-01-05T12:25:00Z",
        },
      ],
    };
    await render(HoldBackHistoryCard);

    const rows = page.getByRole("listitem");
    await expect.element(rows.nth(0).getByText('Held back by "Fast fall"')).toBeVisible();
    await expect.element(rows.nth(0).getByText("Now", { exact: true })).toBeVisible();
    await expect.element(rows.nth(1).getByText('Held back by "Low"')).toBeVisible();
    await expect.element(rows.nth(1).getByText(/→/)).toBeVisible();
    expect(rows.nth(1).getByText("Now", { exact: true }).elements()).toHaveLength(0);
  });

  it("is not there when no rule was held back", async () => {
    api.answer = { totalCount: 0, totalPages: 0, items: [] };
    await render(HoldBackHistoryCard);

    await vi.waitFor(() => expect(api.asked).toHaveLength(1));
    expect(page.getByTestId("hold-back-history").elements()).toHaveLength(0);
  });

  it("asks for the next page", async () => {
    api.answer = {
      totalCount: 11,
      totalPages: 2,
      items: [
        {
          id: "1",
          ruleName: "Low backup",
          heldBackByName: "Low",
          startedAt: "2026-01-05T12:00:00Z",
        },
      ],
    };
    await render(HoldBackHistoryCard);
    await page.getByRole("button", { name: "Next" }).click();

    await vi.waitFor(() => expect(api.asked.at(-1)).toMatchObject({ page: 2 }));
  });
});
