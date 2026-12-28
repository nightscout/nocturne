import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import {
  AlertActorKind,
  AlertTimelineEntryKind,
  type AlertTimelineEntryResponse,
} from "@nocturne/api-client";
import { formatClock, formatDayTime } from "#lib/utils/formatting.js";
import AlertTimeline from "./AlertTimeline.svelte";

const timeline: AlertTimelineEntryResponse[] = [
  {
    kind: AlertTimelineEntryKind.Snoozed,
    at: "2026-11-29T03:00:00Z",
    actorKind: AlertActorKind.Member,
    actorName: "Alex",
    snoozedUntil: "2026-11-29T03:15:00Z",
  },
  {
    kind: AlertTimelineEntryKind.Seen,
    at: "2026-11-29T03:02:00Z",
    actorKind: AlertActorKind.Clock,
    actorName: "Kitchen",
  },
  {
    kind: AlertTimelineEntryKind.Acknowledged,
    at: "2026-11-29T03:05:00Z",
    actorKind: AlertActorKind.System,
  },
];

describe("AlertTimeline", () => {
  it("shows nothing for an alarm with no timeline", async () => {
    await render(AlertTimeline, {
      timeline: [],
      startedAt: "2026-11-29T03:00:00Z",
      endedAt: "2026-11-29T03:10:00Z",
    });
    await expect.element(page.getByTestId("alert-timeline")).not.toBeInTheDocument();
  });

  it("opens to each entry in the order the server gives, with its time", async () => {
    await render(AlertTimeline, {
      timeline,
      startedAt: "2026-11-29T03:00:00Z",
      endedAt: "2026-11-29T03:10:00Z",
    });

    const trigger = page.getByRole("button", { name: /Timeline/ });
    await expect.element(trigger).toMatchTextContent("Timeline (3)");
    await trigger.click();

    const items = page.getByRole("listitem");
    await expect
      .element(items.nth(0))
      .toMatchTextContent(`Snoozed by Alex until ${formatClock("2026-11-29T03:15:00Z")}`);
    await expect.element(items.nth(0)).toMatchTextContent(formatClock("2026-11-29T03:00:00Z"));
    await expect.element(items.nth(1)).toMatchTextContent("Seen by Kitchen (clock)");
    await expect.element(items.nth(2)).toMatchTextContent("Acknowledged by Nocturne");
  });

  it("dates the times of an alarm that runs over midnight", async () => {
    const start = new Date(2026, 10, 29, 23, 50).toISOString();
    const after = new Date(2026, 10, 30, 0, 5).toISOString();
    await render(AlertTimeline, {
      timeline: [
        { kind: AlertTimelineEntryKind.Acknowledged, at: after, actorKind: AlertActorKind.System },
      ],
      startedAt: start,
      endedAt: after,
    });

    await page.getByRole("button", { name: /Timeline/ }).click();

    await expect
      .element(page.getByRole("listitem").nth(0))
      .toMatchTextContent(formatDayTime(after));
  });
});
