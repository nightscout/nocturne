import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  AlertReplayEventKind,
  AlertRuleSeverity,
  type AlertFiringSearchResult,
} from "@nocturne/api-client";
import { remoteCommand } from "#lib/test-stubs/remote-resource.js";

interface Search {
  resolve: (found: AlertFiringSearchResult) => void;
  reject: (reason: unknown) => void;
}

const searches: Search[] = vi.hoisted(() => []);

vi.mock("#lib/api/generated/alertReplays.generated.remote.js", () => ({
  findFirings: remoteCommand(
    () => new Promise((resolve, reject) => searches.push({ resolve, reject }))
  ),
}));

import HistoryCheck from "./HistoryCheck.svelte";
import { defaultPayload } from "./types";

const found = (total: number): AlertFiringSearchResult => ({
  searchedFrom: "2026-04-14T12:00:00Z",
  searchedTo: "2026-04-28T12:00:00Z",
  hasReadings: true,
  total,
  firings: [
    { at: "2026-04-28T03:20:00Z", kind: AlertReplayEventKind.Fired },
    { at: "2026-04-26T02:05:00Z", kind: AlertReplayEventKind.Fired },
  ],
});

const props = (watch: string) => ({
  rule: () => ({}),
  condition: defaultPayload("threshold"),
  severity: AlertRuleSeverity.Warning,
  compact: true,
  watch,
  onOpenReplay: () => {},
});

const count = () => page.getByTestId("alert-history-count");

describe("HistoryCheck", () => {
  beforeEach(() => {
    searches.length = 0;
  });

  it("counts every time the alert would have started, also those the answer does not list", async () => {
    await render(HistoryCheck, props("a"));
    await expect.poll(() => searches).toHaveLength(1);

    searches[0].resolve(found(62));

    await expect
      .element(count())
      .toMatchTextContent("This alert would have started 62 times in the last 14 days.");
  });

  it.each<[string, (late: Search) => void]>([
    ["an answer", (late) => late.resolve(found(9))],
    ["a failure", (late) => late.reject(new Error("network down"))],
  ])(
    "keeps the count of the current conditions when %s for older ones comes late",
    async (_what, settle) => {
      const { rerender } = await render(HistoryCheck, props("a"));
      await expect.poll(() => searches).toHaveLength(1);
      await rerender(props("b"));
      await expect.poll(() => searches, { timeout: 5000 }).toHaveLength(2);
      searches[1].resolve(found(3));
      await expect.element(count()).toMatchTextContent("would have started 3 times");

      settle(searches[0]);
      await new Promise((settled) => setTimeout(settled));

      await expect.element(count()).toMatchTextContent("would have started 3 times");
      expect(page.getByRole("alert").elements()).toHaveLength(0);
    }
  );
});
