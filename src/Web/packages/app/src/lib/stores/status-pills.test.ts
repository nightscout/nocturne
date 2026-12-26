import { afterEach, describe, expect, it, vi } from "vitest";
import {
  AidAlgorithm,
  BasalDeliveryOrigin,
  LoopFailureKind,
  MissingTherapySetting,
  OnBoardSource,
  type V4BasalStatus,
  type V4LoopStatus,
  type V4OnBoardDetail,
  type V4SummaryResponse,
} from "@nocturne/api-client";
import { pillsOf, statusPills } from "./status-pills.svelte";

vi.mock("#lib/api/generated/summaries.generated.remote.js", () => ({ getSummary: vi.fn() }));

const server = vi.hoisted(() => ({ aheadMs: 0 }));
vi.mock("./server-clock.svelte", async (importOriginal) => ({
  ...(await importOriginal<typeof import("./server-clock.svelte")>()),
  serverTime: (now: number) => now + server.aheadMs,
}));

const MINUTE = 60_000;
const NOW = Date.UTC(2026, 5, 14, 9, 30, 0);
const NO_RECORDS = {
  boluses: [],
  carbIntakes: [],
  lacksRowsSince: () => false,
  awaitsFirstRead: () => false,
};

const pills = (summary: V4SummaryResponse, now = NOW) => pillsOf(summary, NO_RECORDS, now);

const detail = (over: V4OnBoardDetail = {}): V4OnBoardDetail => ({
  source: OnBoardSource.Algorithm,
  algorithm: AidAlgorithm.Loop,
  holdsUntilMills: NOW + 10 * MINUTE,
  ...over,
});

const onBoard = (over: V4OnBoardDetail = {}): V4SummaryResponse => ({
  iob: 2.72,
  iobKnown: true,
  iobDetail: detail(over),
  cob: 15,
  cobKnown: true,
  cobDetail: detail(over),
});

it("shows the summary the document came with until the page has its own", () => {
  const source = { ...NO_RECORDS, firstSummary: onBoard() };

  expect(statusPills(source, NOW).iob?.display).toBe(pills(onBoard()).iob?.display);
  expect(statusPills(source, NOW).iob).not.toBeNull();
  expect(statusPills({ ...source, firstSummary: null }, NOW).iob).toBeNull();
  expect(statusPills(source, NOW + 11 * MINUTE).iob).toBeNull();
});

describe("on a device whose clock is wrong", () => {
  afterEach(() => {
    server.aheadMs = 0;
  });

  it.each([
    ["10 minutes slow, still hold", 10, 0, true],
    ["11 minutes slow, have expired", 11, 0, false],
    ["an hour fast, still hold", -60, 60, true],
  ])("IOB, COB and basal served for 10 minutes, %s", (_name, serverAhead, passed, known) => {
    server.aheadMs = serverAhead * MINUTE;
    const firstSummary: V4SummaryResponse = {
      ...onBoard(),
      basal: {
        rate: 1.2,
        origin: BasalDeliveryOrigin.Scheduled,
        holdsUntilMills: NOW + 10 * MINUTE,
      },
    };

    const { iob, cob, basal } = statusPills({ ...NO_RECORDS, firstSummary }, NOW + passed * MINUTE);

    expect([iob?.display, cob?.display, basal?.display]).toEqual(
      known ? ["2.72U", "15g", "1.200U/h"] : [undefined, undefined, undefined]
    );
  });
});

describe("pillsOf with nothing served", () => {
  it.each([
    ["no summary", undefined],
    ["a summary with none of it", {}],
  ])("shows every pill as unknown for %s", (_name, summary) => {
    expect(pillsOf(summary, NO_RECORDS, NOW)).toEqual({
      iob: null,
      cob: null,
      basal: null,
      loop: null,
      iobMissingSettings: [],
      cobMissingSettings: [],
    });
  });

  it("passes on why the server has no IOB and COB", () => {
    const { iobMissingSettings, cobMissingSettings } = pills({
      iobMissingSettings: [MissingTherapySetting.InsulinActionTime],
      cobMissingSettings: [MissingTherapySetting.CarbRatio],
    });

    expect(iobMissingSettings).toEqual([MissingTherapySetting.InsulinActionTime]);
    expect(cobMissingSettings).toEqual([MissingTherapySetting.CarbRatio]);
  });
});

it("passes on that the IOB counts an extended bolus whole", () => {
  expect(pills(onBoard({ extendedBolusCountedWhole: true })).iob?.extendedBolusCountedWhole).toBe(
    true
  );
  expect(pills(onBoard()).iob?.extendedBolusCountedWhole).toBe(false);
});

describe("pillsOf with what a public share is served", () => {
  it("shows the insulin and carbs on board as unknown, with no setting to add", () => {
    const shown = pills({
      iob: 0,
      iobKnown: false,
      iobMissingSettings: [],
      cob: 0,
      cobKnown: false,
      basal: {
        rate: 1.4,
        origin: BasalDeliveryOrigin.Algorithm,
        startMills: NOW - 10 * MINUTE,
        endMills: NOW + 20 * MINUTE,
        holdsUntilMills: NOW + 20 * MINUTE,
      },
    });

    expect(shown).toMatchObject({
      iob: null,
      cob: null,
      loop: null,
      iobMissingSettings: [],
      cobMissingSettings: [],
    });
    expect(shown.basal).toMatchObject({ display: "1.400U/h" });
    expect(shown.basal?.scheduledBasal).toBeUndefined();
    expect(shown.basal?.activeProfile).toBeUndefined();
  });
});

describe("IOB and COB pills", () => {
  it("show the served figures", () => {
    const { iob, cob } = pills(onBoard({ basalIob: 1.5, device: "phone" }));

    expect(iob).toMatchObject({
      display: "2.72U",
      basalIob: 1.5,
      source: "Loop",
      device: "phone",
    });
    expect(cob).toMatchObject({ display: "15g", source: "Loop" });
  });

  it("do not give a basal IOB when the source reports none", () => {
    expect(pills(onBoard()).iob).toMatchObject({ display: "2.72U", basalIob: undefined });
  });

  it("show a real zero as zero", () => {
    const { iob, cob } = pills({ ...onBoard(), iob: 0, cob: 0 });

    expect(iob?.display).toBe("0.00U");
    expect(cob?.display).toBe("0g");
  });

  it("are unknown when the server says so, whatever number it sends", () => {
    const { iob, cob } = pills({ iob: 0, iobKnown: false, cob: 0, cobKnown: false });

    expect(iob).toBeNull();
    expect(cob).toBeNull();
  });

  it("hold through their last instant and are unknown after it", () => {
    const summary = onBoard();
    const last = NOW + 10 * MINUTE;

    expect(pills(summary, last).iob).not.toBeNull();
    expect(pills(summary, last).cob).not.toBeNull();
    expect(pills(summary, last + 1).iob).toBeNull();
    expect(pills(summary, last + 1).cob).toBeNull();
  });

  it.each([
    [{ algorithm: AidAlgorithm.Trio }, "Trio"],
    [{ algorithm: AidAlgorithm.Loop }, "Loop"],
    [{ algorithm: AidAlgorithm.AndroidAps }, "AAPS"],
    [{ algorithm: AidAlgorithm.IAPS }, "iAPS"],
    [{ algorithm: AidAlgorithm.OpenAps }, "OpenAPS"],
    [{ algorithm: AidAlgorithm.Unknown }, "APS"],
    [{ source: OnBoardSource.Pump, algorithm: undefined }, "Pump"],
    [{ source: OnBoardSource.Calculated, algorithm: undefined }, "Calculated"],
  ])("name the source of %o as %s", (over, label) => {
    const { iob, cob } = pills(onBoard(over));

    expect(iob?.source).toBe(label);
    expect(cob?.source).toBe(label);
  });

  it("give the newest bolus and carbs of the last day that have an amount", () => {
    const at = (minutes: number) => NOW - minutes * MINUTE;
    const { iob, cob } = pillsOf(
      onBoard(),
      {
        boluses: [
          { mills: at(-5), insulin: 9 },
          { mills: at(10), insulin: 0 },
          { mills: at(90), insulin: 1 },
          { mills: at(40), insulin: 3 },
        ],
        carbIntakes: [{ mills: at(24 * 60), carbs: 30 }],
        lacksRowsSince: () => false,
        awaitsFirstRead: () => false,
      },
      NOW
    );

    expect(iob?.lastBolus).toEqual({ mills: at(40), insulin: 3 });
    expect(cob?.lastCarbs).toBeUndefined();
  });

  it("say that the last record is pending while its own list waits for the first read", () => {
    const waitingFor = (list: "boluses" | "carbIntakes") => {
      const { iob, cob } = pillsOf(
        onBoard(),
        { ...NO_RECORDS, awaitsFirstRead: (asked) => asked === list },
        NOW
      );
      return { lastBolus: iob?.lastBolus, lastCarbs: cob?.lastCarbs };
    };

    expect(waitingFor("boluses")).toEqual({ lastBolus: "pending", lastCarbs: undefined });
    expect(waitingFor("carbIntakes")).toEqual({ lastBolus: undefined, lastCarbs: "pending" });
  });

  it("give a last record the store has before its first read lands", () => {
    const { iob } = pillsOf(
      onBoard(),
      {
        ...NO_RECORDS,
        boluses: [{ mills: NOW - MINUTE, insulin: 3 }],
        awaitsFirstRead: () => true,
      },
      NOW
    );

    expect(iob?.lastBolus).toEqual({ mills: NOW - MINUTE, insulin: 3 });
  });

  describe("while a list has a gap", () => {
    const recorded = NOW - 40 * MINUTE;
    const lastOf = (list: "boluses" | "carbIntakes", gapToMs: number, mills = recorded) => {
      const { iob, cob } = pillsOf(
        onBoard(),
        {
          boluses: [{ mills, insulin: 3 }],
          carbIntakes: [{ mills, carbs: 30 }],
          lacksRowsSince: (sinceMs, asked) => asked === list && gapToMs > sinceMs,
          awaitsFirstRead: () => false,
        },
        NOW
      );
      return { iob: iob?.display, lastBolus: iob?.lastBolus, lastCarbs: cob?.lastCarbs };
    };
    const lastBolus = { mills: recorded, insulin: 3 };
    const lastCarbs = { mills: recorded, carbs: 30 };

    it("give no last record when the gap can hide a later one", () => {
      expect(lastOf("boluses", NOW)).toEqual({ iob: "2.72U", lastBolus: null, lastCarbs });
      expect(lastOf("carbIntakes", NOW)).toEqual({ iob: "2.72U", lastBolus, lastCarbs: null });
    });

    it("give the last record when the gap ended before it", () => {
      expect(lastOf("boluses", recorded - 1).lastBolus).toEqual(lastBolus);
      expect(lastOf("carbIntakes", recorded - 1).lastCarbs).toEqual(lastCarbs);
    });

    it("do not take a day without a record for a day with none", () => {
      const twoDaysAgo = NOW - 48 * 60 * MINUTE;

      expect(lastOf("boluses", NOW, twoDaysAgo).lastBolus).toBeNull();
      expect(lastOf("boluses", NOW - 24 * 60 * MINUTE, twoDaysAgo).lastBolus).toBeUndefined();
    });
  });
});

describe("basal pill", () => {
  const basal = (over: V4BasalStatus = {}): V4BasalStatus => ({
    rate: 1.2,
    origin: BasalDeliveryOrigin.Algorithm,
    scheduledRate: 0.9,
    profileName: "Day",
    startMills: NOW - 5 * MINUTE,
    endMills: NOW + 25 * MINUTE,
    holdsUntilMills: NOW + 25 * MINUTE,
    ...over,
  });
  const scheduled = basal({
    rate: 0.9,
    origin: BasalDeliveryOrigin.Inferred,
    startMills: undefined,
    endMills: undefined,
  });
  const basalInjection = { units: 18, mills: NOW - 9 * 60 * MINUTE, estimatedRate: 0.75 };

  it("shows a running temp basal with its times", () => {
    expect(pills({ basal: basal() }).basal).toEqual({
      display: "1.200U/h",
      scheduledBasal: 0.9,
      activeProfile: "Day",
      tempBasal: { rate: 1.2, startTime: NOW - 5 * MINUTE, duration: 30, remaining: 25 },
    });
  });

  it("shows a suspended pump as suspended, not as a temp basal of 0", () => {
    const { basal: pill } = pills({
      basal: basal({ rate: 0, origin: BasalDeliveryOrigin.Suspended, endMills: undefined }),
    });

    expect(pill?.display).toBe("0.000U/h");
    expect(pill?.suspension).toEqual({ startTime: NOW - 5 * MINUTE });
    expect(pill?.tempBasal).toBeUndefined();
  });

  it("shows a temp basal of 0 as a temp basal, not as a suspended pump", () => {
    const { basal: pill } = pills({ basal: basal({ rate: 0 }) });

    expect(pill?.display).toBe("0.000U/h");
    expect(pill?.suspension).toBeUndefined();
    expect(pill?.tempBasal).toMatchObject({ rate: 0, duration: 30, remaining: 25 });
  });

  it("shows a temp basal set by hand with its times and the scheduled rate", () => {
    const { basal: pill } = pills({ basal: basal({ origin: BasalDeliveryOrigin.Manual }) });

    expect(pill?.scheduledBasal).toBe(0.9);
    expect(pill?.tempBasal).toMatchObject({ rate: 1.2, duration: 30, remaining: 25 });
  });

  it.each([
    ["the schedule", BasalDeliveryOrigin.Inferred],
    ["a pump on its schedule", BasalDeliveryOrigin.Scheduled],
  ])("shows no temp basal for %s", (_name, origin) => {
    const { basal: pill } = pills({ basal: { ...scheduled, origin } });

    expect(pill?.display).toBe("0.900U/h");
    expect(pill?.tempBasal).toBeUndefined();
  });

  it("is unknown once the rate no longer holds", () => {
    expect(pills({ basal: basal() }, NOW + 25 * MINUTE + 1).basal).toBeNull();
  });

  it("shows the last dose rather than the schedule's rate", () => {
    expect(pills({ basal: scheduled, basalInjection }).basal).toEqual({
      display: "18 U",
      injection: basalInjection,
    });
    expect(pills({ basalInjection }).basal?.injection).toEqual(basalInjection);
  });

  it("shows a pump's rate rather than the last dose", () => {
    const { basal: pill } = pills({ basal: basal(), basalInjection });

    expect(pill?.display).toBe("1.200U/h");
    expect(pill?.injection).toBeUndefined();
  });
});

describe("loop pill", () => {
  const loop = (over: V4LoopStatus = {}): V4LoopStatus => ({
    algorithm: AidAlgorithm.Loop,
    cycleMills: NOW,
    warnFromMills: NOW + 30 * MINUTE,
    urgentFromMills: NOW + 60 * MINUTE,
    ...over,
  });
  const at = (minutes: number, over: V4LoopStatus = {}) =>
    pills({ loop: loop(over) }, NOW + minutes * MINUTE).loop;

  it.each([
    [0, "looping", "none"],
    [29, "looping", "none"],
    [30, "warning", "warn"],
    [59, "warning", "warn"],
    [60, "warning", "urgent"],
  ])("with no newer cycle after %i minutes is %s at level %s", (minutes, status, level) => {
    expect(at(minutes)).toMatchObject({ status, level });
  });

  it("is enacted until the served instant", () => {
    const enactedUntilMills = NOW + 15 * MINUTE;

    expect(at(15, { enactedUntilMills })?.status).toBe("enacted");
    expect(at(16, { enactedUntilMills })?.status).toBe("looping");
  });

  it("is an error for a cycle that failed, and gives the loop's reason", () => {
    const failure = LoopFailureKind.Reported;

    expect(at(1, { failure, failureReason: "Missing glucose" })).toMatchObject({
      status: "error",
      level: "urgent",
      failure,
      failureReason: "Missing glucose",
    });
  });

  it("is an error for a command the pump did not receive, though the loop gave no reason", () => {
    const failure = LoopFailureKind.CommandNotReceived;

    expect(at(1, { failure })).toMatchObject({
      status: "error",
      failure,
      failureReason: undefined,
    });
  });

  it("dates the last command by its own time", () => {
    const mills = NOW - 12 * MINUTE;

    expect(at(0, { enacted: { mills, rate: 0.75, duration: 30 } })?.lastEnacted?.time).toBe(mills);
  });

  it("gives what the cycle acted on", () => {
    expect(at(0, { iob: 2.7, cob: 10, eventualBg: 130 })).toMatchObject({
      lastLoopTime: NOW,
      iob: 2.7,
      cob: 10,
      eventualBG: 130,
    });
  });

  it("names Rockit by its data source", () => {
    const algorithm = AidAlgorithm.OpenAps;

    expect(at(0, { algorithm, dataSource: "rockit" })?.loopName).toBe("Rockit");
    expect(at(0, { algorithm })?.loopName).toBe("OpenAPS");
  });

  it.each([
    [{ rate: 0.75, duration: 30 }, "temp_basal"],
    [{ rate: 0, duration: 30 }, "temp_basal"],
    [{ rate: 0, duration: 0 }, "cancel"],
    [{ rate: 0, duration: 0, bolusVolume: 0.3 }, "bolus"],
  ])("reads the command %o as %s", (enacted, type) => {
    expect(at(0, { enacted })?.lastEnacted).toMatchObject({ time: NOW, type, ...enacted });
  });
});
