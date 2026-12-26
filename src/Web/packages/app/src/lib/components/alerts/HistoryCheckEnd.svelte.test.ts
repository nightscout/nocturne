import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it, vi } from "vitest";
import { AlertReplayEventKind, AlertRuleSeverity } from "@nocturne/api-client";
import { remoteCommand } from "#lib/test-stubs/remote-resource.js";

const firing: { endedAt: string | undefined } = vi.hoisted(() => ({ endedAt: undefined }));

vi.mock("#lib/api/generated/alertReplays.generated.remote.js", () => ({
  findFirings: remoteCommand(async () => ({
    searchedFrom: "2026-04-14T12:00:00Z",
    searchedTo: "2026-04-28T12:00:00Z",
    hasReadings: true,
    total: 1,
    firings: [{ at: "2026-04-28T03:20:00Z", kind: AlertReplayEventKind.Fired, ...firing }],
  })),
}));

import { formatDayTime } from "#lib/utils/formatting.js";
import HistoryCheck from "./HistoryCheck.svelte";
import { defaultPayload } from "./types";

const props = () => ({
  rule: () => ({}),
  condition: defaultPayload("threshold"),
  severity: AlertRuleSeverity.Warning,
  compact: true,
  onOpenReplay: () => {},
});

describe("HistoryCheck end of an alert", () => {
  it("says when the alert would have ended", async () => {
    firing.endedAt = "2026-04-28T04:05:00Z";

    await render(HistoryCheck, props());

    await expect
      .element(page.getByTestId("alert-history"))
      .toMatchTextContent(`It would have ended: ${formatDayTime(new Date(firing.endedAt))}`);
  });

  it("says nothing of an end when the search found none", async () => {
    firing.endedAt = undefined;

    await render(HistoryCheck, props());

    await expect.element(page.getByTestId("alert-history-count")).toBeVisible();
    expect(page.getByText("It would have ended").elements()).toHaveLength(0);
  });
});
