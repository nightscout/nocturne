import { describe, expect, it } from "vitest";
import { RelayNoticeKind } from "@nocturne/api-client";
import { relayNoticeText, siteTime } from "./relay-notice.js";

const since = "2026-12-25T08:01:00.000Z";
const notice = { site: "Alex at home", since, timeZone: "America/New_York" };

describe("siteTime", () => {
  it("is in the site's time zone and names it", () => {
    expect(siteTime(since, "America/New_York").replace(/\u202f/g, " ")).toBe(
      "Dec 25, 3:01 AM, New York time"
    );
  });

  it.each([undefined, "Not/AZone"])("is in UTC for the time zone %s", (zone) => {
    expect(siteTime(since, zone).replace(/\u202f/g, " ")).toBe("Dec 25, 8:01 AM, UTC");
  });
});

describe("relayNoticeText", () => {
  it("names the site, the start and the way alerts take now", () => {
    const text = relayNoticeText({ ...notice, kind: RelayNoticeKind.RelayStopped });

    expect(text).toMatch(/^Alex at home: .*since Dec 25, 3:01\sAM, New York time\./);
    expect(text).toContain("fallback channels");
    expect(text).toContain("Open Nocturne");
  });

  it("says that alerts come the usual way again", () => {
    const text = relayNoticeText({ ...notice, kind: RelayNoticeKind.RelayRestored });

    expect(text).toMatch(/^Alex at home: .*again/);
    expect(text).not.toContain("fallback");
  });
});
