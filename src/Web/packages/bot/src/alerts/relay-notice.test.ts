import { describe, expect, it } from "vitest";
import { RelayNoticeKind } from "@nocturne/api-client";
import { relayNoticeText, siteTime } from "./relay-notice.js";

const since = "2026-12-25T08:01:00.000Z";
const notice = { site: "Alex at home", since, clock: { timeZone: "America/New_York" } };

describe("siteTime", () => {
  it("is in the site's time zone and names it", () => {
    expect(siteTime(since, notice.clock).replace(/\u202f/g, " ")).toBe(
      "Dec 25, 3:01 AM, New York time"
    );
  });

  it("is in the clock the owner of the site chose", () => {
    const evening = siteTime("2026-12-25T20:01:00.000Z", { ...notice.clock, hourCycle: "h23" });

    expect(evening).toBe("Dec 25, 15:01, New York time");
  });

  it.each([undefined, "Not/AZone"])("is in UTC for the time zone %s", (timeZone) => {
    expect(siteTime(since, { timeZone }).replace(/\u202f/g, " ")).toBe("Dec 25, 8:01 AM, UTC");
  });
});

describe("relayNoticeText", () => {
  it("names the site, the start and the way alerts take now", () => {
    const text = relayNoticeText({ ...notice, kind: RelayNoticeKind.RelayStopped });

    expect(text).toMatch(/^Alex at home: .*since Dec 25, 3:01\sAM, New York time\./);
    expect(text).toContain("fallback channels");
    expect(text).toContain("Open Nocturne");
  });

  it.each([RelayNoticeKind.RelayStopped, RelayNoticeKind.RelayRestored])(
    "mentions nobody whatever the site is named (%s)",
    (kind) => {
      expect(relayNoticeText({ ...notice, site: "@everyone <!channel>", kind })).not.toMatch(
        /@everyone|<!channel>/
      );
    }
  );

  it("says that alerts come the usual way again", () => {
    const text = relayNoticeText({ ...notice, kind: RelayNoticeKind.RelayRestored });

    expect(text).toMatch(/^Alex at home: .*again/);
    expect(text).not.toContain("fallback");
  });
});
