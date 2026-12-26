import { describe, it, expect } from "vitest";
import { parseChatAlertDispatch, parseChatRelayNotice } from "./parse-dispatch.js";

const payload = {
  alertType: null,
  ruleName: "Urgent low",
  glucoseValue: 54,
  trend: null,
  trendRate: null,
  readingTimestamp: "2026-01-01T00:00:00.000Z",
  excursionId: "018f2a1b-3c4d-7000-8000-000000000001",
  instanceId: "018f2a1b-3c4d-7000-8000-000000000002",
  tenantId: "018f2a1b-3c4d-7000-8000-a1b2c3d4e5f6",
  subjectName: "Alex",
  activeExcursionCount: 1,
  severity: "critical",
};

const event = {
  deliveryId: "d-1",
  channelType: "discord_dm",
  destination: "c-1",
  tenantSlug: "acme",
  payload,
};

const parse = (over: Record<string, unknown>) =>
  parseChatAlertDispatch({ ...event, payload: { ...payload, ...over } });

describe("parseChatAlertDispatch", () => {
  it("reads a dispatch the API sends, with its nulls as absent values", () => {
    const parsed = parseChatAlertDispatch(event);

    expect(parsed?.payload.ruleName).toBe("Urgent low");
    expect(parsed?.payload.glucoseValue).toBe(54);
    expect(parsed?.payload.trend).toBeUndefined();
    expect(parsed?.payload.alertType).toBeUndefined();
  });

  it.each([null, undefined, "54"])(
    "reads a glucose value of %j as unknown, never as a number",
    (glucoseValue) => {
      expect(parse({ glucoseValue })?.payload.glucoseValue).toBeUndefined();
    }
  );

  it("reads the trend and its rate", () => {
    expect(parse({ trend: "SingleDown", trendRate: -2.4 })?.payload).toMatchObject({
      trend: "SingleDown",
      trendRate: -2.4,
    });
  });

  it("reads what the recipient may change, and who manages the profile", () => {
    const recipient = {
      canSetTherapy: true,
      canChangeRule: true,
      hasFullAccess: false,
      profileSource: "Synced",
      profileApp: "Loop",
    };

    expect(parseChatAlertDispatch({ ...event, recipient })?.recipient).toEqual(recipient);
  });

  it("reads the units, time zone and clock of the recipient", () => {
    const display = { glucoseUnits: "Mmol", timeZone: "America/New_York", timeFormat: "24" };

    expect(parseChatAlertDispatch({ ...event, recipient: { display } })?.recipient.display).toEqual(
      { unit: "mmol/L", timeZone: "America/New_York", hourCycle: "h23" }
    );
  });

  it.each([undefined, null, "mmol"])(
    "reads a display of %j as one that was not sent",
    (display) => {
      expect(
        parseChatAlertDispatch({ ...event, recipient: { display } })?.recipient.display
      ).toBeUndefined();
    }
  );

  it("reads a fact an older API does not send as one the recipient lacks", () => {
    const recipient = { canSetTherapy: true, hasFullAccess: true };

    expect(parseChatAlertDispatch({ ...event, recipient })?.recipient).toEqual({
      ...recipient,
      canChangeRule: false,
    });
  });

  it.each([
    ["that is absent, as an older API leaves it", undefined],
    ["that is null", null],
    ["with no fields", {}],
    [
      "whose fields are not booleans",
      { canSetTherapy: "true", canChangeRule: "true", hasFullAccess: 1 },
    ],
  ])("reads a recipient %s as one who can change nothing", (_what, recipient) => {
    expect(parseChatAlertDispatch({ ...event, recipient })?.recipient).toEqual({
      canSetTherapy: false,
      canChangeRule: false,
      hasFullAccess: false,
    });
  });

  it("delivers a severity this build does not know", () => {
    expect(parse({ severity: "emergency" })?.payload.severity).toBe("emergency");
  });

  it("delivers an alert type this build does not know", () => {
    expect(parse({ alertType: "glucose_variability" })?.payload.alertType).toBe(
      "glucose_variability"
    );
  });

  it("delivers a payload kind this build does not know", () => {
    expect(parse({ kind: "digest" })?.payload.kind).toBe("digest");
  });

  it("reads a held notice's facts, keeping only the pairs that are objects", () => {
    const parsed = parse({
      kind: "held",
      heldFacts: [{ fact: "glucose", reason: "stale" }, "pump", { fact: 3, reason: "absent" }],
    });

    expect(parsed?.payload.heldFacts).toEqual([
      { fact: "glucose", reason: "stale" },
      { fact: undefined, reason: "absent" },
    ]);
  });

  it("reads held facts that are not a list as none", () => {
    expect(parse({ heldFacts: "glucose" })?.payload.heldFacts).toBeUndefined();
  });

  it("reads what met the condition, keeping each field only when it has its type", () => {
    const parsed = parse({
      metBy: [
        { leafId: 0, kind: "predicted", curve: "zt", offsetMinutes: 25, value: 62.5 },
        "x",
        { kind: 3, value: "12" },
      ],
    });

    expect(parsed?.payload.metBy).toEqual([
      { leafId: 0, kind: "predicted", curve: "zt", offsetMinutes: 25, value: 62.5 },
      {
        leafId: undefined,
        kind: undefined,
        curve: undefined,
        offsetMinutes: undefined,
        value: undefined,
      },
    ]);
  });

  it("reads the limit a condition compared with and the fact it came from", () => {
    const parsed = parse({
      metBy: [
        {
          leafId: 0,
          kind: "threshold",
          value: 66,
          limit: 70,
          limitFact: "target_low",
          limitOffset: -10,
        },
        { kind: "threshold", value: 76, limit: "80", limitFact: 1, limitOffset: "x" },
      ],
    });

    expect(parsed?.payload.metBy?.[0]).toMatchObject({
      limit: 70,
      limitFact: "target_low",
      limitOffset: -10,
    });
    expect(parsed?.payload.metBy?.[1]?.limitOffset).toBeUndefined();
    expect(parsed?.payload.metBy?.[1]?.limit).toBeUndefined();
    expect(parsed?.payload.metBy?.[1]?.limitFact).toBeUndefined();
  });

  it("delivers a payload with a field this build does not know", () => {
    expect(parse({ batteryLevel: 40 })).toBeDefined();
  });

  it("delivers a timestamp with no offset", () => {
    expect(parse({ readingTimestamp: "2026-01-01T00:00:00" })?.payload.readingTimestamp).toBe(
      "2026-01-01T00:00:00"
    );
  });

  it("delivers ids that are not RFC 9562 GUIDs", () => {
    const id = "33333333-3333-3333-3333-333333333333";

    expect(parse({ excursionId: id, tenantId: id })?.payload.tenantId).toBe(id);
  });

  it.each(["excursionId", "tenantId"])("refuses a payload with no %s", (name) => {
    const { [name]: _omitted, ...rest } = payload as Record<string, unknown>;

    expect(parseChatAlertDispatch({ ...event, payload: rest })).toBeUndefined();
  });

  it.each(["ruleName", "subjectName", "readingTimestamp"])(
    "delivers a payload with no %s",
    (name) => {
      const { [name]: _omitted, ...rest } = payload as Record<string, unknown>;

      expect(parseChatAlertDispatch({ ...event, payload: rest })?.payload).toMatchObject({
        [name]: "",
      });
    }
  );

  it("delivers a payload whose rule name is not a string", () => {
    expect(parse({ ruleName: 7 })?.payload.ruleName).toBe("");
  });

  it.each(["deliveryId", "channelType", "destination", "tenantSlug"])(
    "refuses an event with no %s",
    (name) => {
      const { [name]: _omitted, ...rest } = event as Record<string, unknown>;

      expect(parseChatAlertDispatch(rest)).toBeUndefined();
    }
  );

  it("refuses a body that is not an object", () => {
    expect(parseChatAlertDispatch(null)).toBeUndefined();
    expect(parseChatAlertDispatch("alert")).toBeUndefined();
  });
});

describe("parseChatRelayNotice", () => {
  const notice = {
    deliveryId: "n-1",
    channelType: "resend_email",
    destination: "alerts@example.org",
    tenantSlug: "acme",
    kind: "relay_stopped",
    site: "Alex at home",
    since: "2026-12-25T08:01:00Z",
    timeZone: "America/New_York",
    timeFormat: "24",
  };

  it("reads a notice the API sends", () => {
    const { timeZone, timeFormat: _, ...rest } = notice;
    expect(parseChatRelayNotice(notice)).toEqual({
      ...rest,
      clock: { timeZone, hourCycle: "h23" },
    });
    expect(parseChatRelayNotice({ ...rest, timeZone: null, timeFormat: null })?.clock).toEqual({});
  });

  it.each([
    ["a kind it cannot word", { kind: "fire" }],
    ["no destination", { destination: undefined }],
    ["no time", { since: "soon" }],
  ])("refuses one with %s", (_, over) => {
    expect(parseChatRelayNotice({ ...notice, ...over })).toBeUndefined();
  });
});
