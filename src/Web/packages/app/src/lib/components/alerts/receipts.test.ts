import { describe, expect, it } from "vitest";
import {
  AlertActorKind,
  AlertTimelineEntryKind,
  AlertUndeliveredReason,
  type AlertReceiptResponse,
  type AlertTimelineEntryResponse,
} from "@nocturne/api-client";
import { formatClock, formatDayTime } from "#lib/utils/formatting.js";
import {
  actorName,
  receiptActor,
  seenBy,
  timelineEntryText,
  timelineTimeFormat,
} from "./receipts.svelte";

const seenAt = new Date().toISOString();

const publicLink: AlertReceiptResponse = { actorKind: AlertActorKind.PublicLink, seenAt };
const guest: AlertReceiptResponse = {
  actorKind: AlertActorKind.Guest,
  actorLabel: "Grandma",
  seenAt,
};
const clock: AlertReceiptResponse = {
  actorKind: AlertActorKind.Clock,
  actorLabel: "Kitchen",
  seenAt,
};
const member: AlertReceiptResponse = {
  actorKind: AlertActorKind.Member,
  actorLabel: "Alex",
  seenAt,
};

describe("receipts", () => {
  it("names each kind of viewer, with a fallback for one with no label", () => {
    expect(receiptActor(publicLink)).toBe("Public link");
    expect(receiptActor(guest)).toBe("Grandma (guest link)");
    expect(receiptActor({ ...guest, actorLabel: undefined })).toBe("Guest (guest link)");
    expect(receiptActor(clock)).toBe("Kitchen (clock)");
    expect(receiptActor({ ...clock, actorLabel: undefined })).toBe("Clock (clock)");
    expect(receiptActor(member)).toBe("Alex");
    expect(receiptActor({ ...member, actorLabel: undefined })).toBe("A member");
  });

  it("is null when nobody has seen the alarm", () => {
    expect(seenBy(undefined)).toBeNull();
    expect(seenBy([])).toBeNull();
  });

  it("lists the viewers in one sentence with the language's own list words", () => {
    expect(seenBy([publicLink])).toBe("Seen by Public link");
    expect(seenBy([publicLink, guest])).toBe("Seen by Public link and Grandma (guest link)");
    expect(seenBy([publicLink, guest, clock])).toBe(
      "Seen by Public link, Grandma (guest link), and Kitchen (clock)"
    );
  });
});

describe("actorName", () => {
  it("names the kinds of actor that only the timeline holds", () => {
    expect(actorName(AlertActorKind.App, "xDrip+")).toBe("xDrip+ (app)");
    expect(actorName(AlertActorKind.App, null)).toBe("An app");
    expect(actorName(AlertActorKind.Credential, "instance-key:ab12")).toBe(
      "instance-key:ab12 (access key)"
    );
    expect(actorName(AlertActorKind.Credential, undefined)).toBe("An access key");
    expect(actorName(AlertActorKind.NightscoutClient, null)).toBe("A Nightscout client");
    expect(actorName(AlertActorKind.System, null)).toBe("Nocturne");
  });
});

describe("timelineEntryText", () => {
  const at = "2026-11-29T03:00:00Z";
  const until = "2026-11-29T03:15:00Z";
  const entry = (over: Partial<AlertTimelineEntryResponse>): AlertTimelineEntryResponse => ({
    at,
    actorKind: AlertActorKind.Member,
    actorName: "Alex",
    ...over,
  });

  it("says what was done to the alarm and who did it", () => {
    expect(
      timelineEntryText(entry({ kind: AlertTimelineEntryKind.Snoozed, snoozedUntil: until }))
    ).toBe(`Snoozed by Alex until ${formatClock(until)}`);
    expect(
      timelineEntryText(
        entry({
          kind: AlertTimelineEntryKind.SnoozeExtended,
          actorKind: AlertActorKind.System,
          actorName: undefined,
          snoozedUntil: until,
        })
      )
    ).toBe(`Snooze extended by Nocturne until ${formatClock(until)}`);
    expect(
      timelineEntryText(
        entry({ kind: AlertTimelineEntryKind.SnoozeEnded, actorKind: AlertActorKind.System })
      )
    ).toBe("The snooze ended. The alert was still active.");
    expect(
      timelineEntryText(
        entry({
          kind: AlertTimelineEntryKind.Acknowledged,
          actorKind: AlertActorKind.Guest,
          actorName: "Grandma",
        })
      )
    ).toBe("Acknowledged by Grandma (guest link)");
    expect(timelineEntryText(entry({ kind: AlertTimelineEntryKind.Muted }))).toBe(
      "Muted by Alex, for that person only"
    );
    expect(
      timelineEntryText(
        entry({
          kind: AlertTimelineEntryKind.AcknowledgementEnded,
          actorKind: AlertActorKind.System,
        })
      )
    ).toBe(
      "There was no data for more than 30 minutes, and the alert was still active. The acknowledgement ended."
    );
    expect(
      timelineEntryText(
        entry({
          kind: AlertTimelineEntryKind.Seen,
          actorKind: AlertActorKind.Clock,
          actorName: "Kitchen",
        })
      )
    ).toBe("Seen by Kitchen (clock)");
  });

  it("says which screen showed the alarm, with or without sound, and that it was seen there", () => {
    const tv = { actorKind: AlertActorKind.Screen, actorName: "Living room TV" };
    const shown = { ...tv, kind: AlertTimelineEntryKind.Shown };
    expect(timelineEntryText(entry({ ...shown, soundPlayed: true }))).toBe(
      "Shown on Living room TV, with sound"
    );
    expect(timelineEntryText(entry({ ...shown, soundPlayed: false }))).toBe(
      "Shown on Living room TV, without sound"
    );
    expect(timelineEntryText(entry({ ...tv, kind: AlertTimelineEntryKind.Seen }))).toBe(
      "Seen at Living room TV"
    );
    expect(actorName(AlertActorKind.Screen, "Living room TV")).toBe("Living room TV (screen)");
  });

  it.each([
    [AlertUndeliveredReason.NotConnected, "none that can show it was connected"],
    [AlertUndeliveredReason.NotSetUp, "none is set up for this alert"],
    [AlertUndeliveredReason.RateLimited, "there were too many alerts in one minute"],
  ])("says which kind of device the alarm did not reach, and why: %s", (undeliveredReason, why) => {
    const undelivered = { kind: AlertTimelineEntryKind.Undelivered, undeliveredReason };
    expect(timelineEntryText(entry({ ...undelivered, undeliveredTo: "companion" }))).toBe(
      `Not delivered to a Companion: ${why}`
    );
  });

  it("names the alert that silenced it, and says when the silence ended", () => {
    const system = { actorKind: AlertActorKind.System, actorName: undefined };
    expect(
      timelineEntryText(
        entry({ ...system, kind: AlertTimelineEntryKind.Superseded, supersededBy: "Urgent low" })
      )
    ).toBe('Silenced because "Urgent low" was active');
    expect(timelineEntryText(entry({ ...system, kind: AlertTimelineEntryKind.Superseded }))).toBe(
      "Silenced because an alert that replaces this one was active"
    );
    expect(
      timelineEntryText(entry({ ...system, kind: AlertTimelineEntryKind.SupersessionEnded }))
    ).toBe("The silence ended. The alert was still active.");
  });

  it("says why an alert was not silenced by one that nobody gets", () => {
    const unheard = {
      actorKind: AlertActorKind.System,
      actorName: undefined,
      kind: AlertTimelineEntryKind.SupersederUnheard,
    };
    expect(timelineEntryText(entry({ ...unheard, supersededBy: "Urgent low" }))).toBe(
      'Not silenced by "Urgent low", because no channel of that alert works'
    );
    expect(timelineEntryText(entry(unheard))).toBe(
      "Not silenced by an alert that replaces this one, because no channel of that alert works"
    );
  });
});

describe("timelineTimeFormat", () => {
  const local = (day: number, hour: number) => new Date(2026, 10, day, hour, 30).toISOString();

  it("writes the time of day alone while the alarm stays in one day", () => {
    const format = timelineTimeFormat(local(29, 9), local(29, 11));

    expect(format(local(29, 10))).toBe(formatClock(local(29, 10)));
  });

  it("writes the date too for a time on another day than the alarm started", () => {
    const format = timelineTimeFormat(local(29, 9), local(29, 11));

    expect(format(local(30, 1))).toBe(formatDayTime(local(30, 1)));
  });

  it("writes the date for every time of an alarm that runs over midnight", () => {
    const format = timelineTimeFormat(local(29, 23), local(30, 1));

    expect(format(local(29, 23))).toBe(formatDayTime(local(29, 23)));
    expect(format(local(30, 0))).toBe(formatDayTime(local(30, 0)));
  });

  it("dates the snooze end in an entry's text the same way", () => {
    const format = timelineTimeFormat(local(29, 23), local(30, 1));
    const entry: AlertTimelineEntryResponse = {
      kind: AlertTimelineEntryKind.Snoozed,
      at: local(29, 23),
      actorKind: AlertActorKind.Member,
      actorName: "Alex",
      snoozedUntil: local(30, 0),
    };

    expect(timelineEntryText(entry, format)).toBe(
      `Snoozed by Alex until ${formatDayTime(local(30, 0))}`
    );
  });
});
