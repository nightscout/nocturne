import { describe, it, expect, vi, afterEach } from "vitest";
import {
  ddataDocuments,
  deltaEntry,
  legacyFamilies,
  oldestFirst,
  LegacyDeltaBuffer,
  LEGACY_DELTA_WINDOW_MS,
  type StorageEventType,
} from "./legacy-delta.js";
import type { Payload } from "./payload.js";

describe("legacyFamilies", () => {
  it("names each v1 collection once for the v1 and V4 categories that feed it", () => {
    expect(legacyFamilies(["entries", "glucose", "care", "heartrate"])).toEqual([
      "entries",
      "treatments",
    ]);
  });

  it("names food for a credential that may read it", () => {
    expect(legacyFamilies(["food", "settings"])).toEqual(["food"]);
  });
});

describe("ddataDocuments", () => {
  it("dates each document and orders them oldest first, dropping what is not a document", () => {
    expect(
      ddataDocuments("devicestatus", [
        { _id: "b", created_at: "2026-11-14T00:05:00Z" },
        null,
        { _id: "a", mills: Date.UTC(2026, 10, 14) },
      ])
    ).toEqual([
      { _id: "a", mills: Date.UTC(2026, 10, 14) },
      { _id: "b", created_at: "2026-11-14T00:05:00Z", mills: Date.UTC(2026, 10, 14, 0, 5) },
    ]);
  });

  it.each([
    [{ uploaderBattery: 65 }, { uploader: { battery: 65 } }],
    [
      { uploader: { battery: 1, name: "phone" }, uploaderBattery: 65 },
      { uploader: { battery: 65 } },
    ],
    [{ uploader: null, uploaderBattery: 65 }, { uploader: { battery: 65 } }],
    [{ uploader: { battery: 42, name: "phone" } }, { uploader: { battery: 42, name: "phone" } }],
    [{ uploader: null }, { uploader: null }],
    [{}, {}],
  ])("holds the battery of %j as the uploader's, in a read and in a delta", (sent, held) => {
    const doc = { _id: "a", mills: 1, ...sent };
    const expected = { _id: "a", mills: 1, ...held };

    expect(ddataDocuments("devicestatus", [doc])).toEqual([expected]);
    for (const event of ["create", "update"] as const) {
      expect(deltaEntry(event, { colName: "devicestatus", doc })?.doc).toEqual(expected);
    }
  });

  it("orders documents that arrive out of order", () => {
    expect(
      ddataDocuments("devicestatus", [
        { _id: "b", mills: 2 },
        { _id: "c", mills: 3 },
        { _id: "a", mills: 1 },
      ]).map((doc) => doc._id)
    ).toEqual(["a", "b", "c"]);
  });
});

describe("oldestFirst", () => {
  it("orders the records of the full data oldest first, and leaves the rest as served", () => {
    const newestFirst = [{ mills: 3 }, { mills: 2 }, { mills: 1 }];
    const data = {
      sgvs: newestFirst,
      treatments: newestFirst,
      profiles: newestFirst,
      dbstats: { dataSize: 1 },
    };

    expect(oldestFirst(data)).toEqual({
      sgvs: [{ mills: 1 }, { mills: 2 }, { mills: 3 }],
      treatments: [{ mills: 1 }, { mills: 2 }, { mills: 3 }],
      profiles: newestFirst,
      dbstats: { dataSize: 1 },
    });
  });
});

describe("oldestFirst, for each kind of entry", () => {
  it.each(["sgvs", "mbgs", "cals"])("orders %s oldest first", (key) => {
    expect(oldestFirst({ [key]: [{ mills: 2 }, { mills: 1 }] })).toEqual({
      [key]: [{ mills: 1 }, { mills: 2 }],
    });
  });
});

describe("oldestFirst, for records of one time", () => {
  it("keeps the one the API serves first as the last", () => {
    const { sgvs } = oldestFirst({
      sgvs: [
        { _id: "b", mills: 2 },
        { _id: "a", mills: 2 },
        { _id: "c", mills: 1 },
      ],
    });

    expect(sgvs).toEqual([
      { _id: "c", mills: 1 },
      { _id: "a", mills: 2 },
      { _id: "b", mills: 2 },
    ]);
  });
});

describe("deltaEntry", () => {
  it("reads an entry by its type", () => {
    expect(deltaEntry("create", { colName: "entries", doc: { type: "cal", date: 5 } })).toEqual({
      family: "entries",
      key: "cals",
      doc: { type: "cal", date: 5, mills: 5 },
    });
  });

  it("dates a record from created_at when it carries no mills", () => {
    const entry = deltaEntry("create", {
      colName: "treatments",
      doc: { _id: "t1", created_at: "2026-11-14T00:00:00Z" },
    });

    expect(entry?.doc).toEqual({
      _id: "t1",
      created_at: "2026-11-14T00:00:00Z",
      mills: Date.UTC(2026, 10, 14),
    });
  });

  it("dates a reading from dateString when it carries no other time", () => {
    const entry = deltaEntry("create", {
      colName: "entries",
      doc: { _id: "e1", sgv: 120, dateString: "2026-11-14T00:00:00Z" },
    });

    expect(entry?.doc).toMatchObject({ _id: "e1", mills: Date.UTC(2026, 10, 14) });
  });

  it("reports a deleted treatment as a removal", () => {
    expect(
      deltaEntry("delete", {
        colName: "treatments",
        identifier: "t1",
        doc: { _id: "t1", mills: 9 },
      })
    ).toEqual({
      family: "treatments",
      key: "treatments",
      doc: { _id: "t1", action: "remove", mills: 9 },
    });
  });

  it.each([
    [
      "create",
      { colName: "food", doc: { _id: "f1", name: "Toast" } },
      { _id: "f1", name: "Toast" },
    ],
    [
      "update",
      { colName: "food", doc: { _id: "f1", name: "Toast" } },
      { _id: "f1", name: "Toast", action: "update" },
    ],
    [
      "delete",
      { colName: "food", identifier: "f1", doc: { _id: "f1" } },
      { _id: "f1", action: "remove" },
    ],
    ["delete", { colName: "food", identifier: "f1" }, { _id: "f1", action: "remove" }],
  ] as const)(
    "puts a food %s in the food delta the way its client merges it",
    (eventType, event, doc) => {
      expect(deltaEntry(eventType, { ...event })).toEqual({ family: "food", key: "food", doc });
    }
  );

  it("names the collection alone for a deleted entry", () => {
    expect(
      deltaEntry("delete", {
        colName: "entries",
        identifier: "e1",
        doc: { _id: "e1", type: "sgv" },
      })
    ).toEqual({
      family: "entries",
      key: "sgvs",
    });
  });

  it.each([
    ["glucose", "sensorGlucose", "entries", "sgvs"],
    ["glucose", "meterGlucose", "entries", "mbgs"],
    ["glucose", "calibration", "entries", "cals"],
    ["glucose", "bgCheck", "entries", "treatments"],
    ["device", "deviceEvent", "devicestatus", "treatments"],
    ["device", "pumpSnapshot", "devicestatus", "devicestatus"],
    ["care", "tempBasal", "treatments", "treatments"],
    ["care", "stateSpan", "treatments", "treatments"],
    ["device", "stateSpan", "devicestatus", "treatments"],
  ])(
    "puts a %s %s under the collection a v1 client reads it from",
    (colName, recordType, family, key) => {
      expect(deltaEntry("create", { colName, recordType, doc: { id: "x" } })).toEqual({
        family,
        key,
      });
    }
  );

  it("ignores a category no classic client reads", () => {
    expect(deltaEntry("create", { colName: "heartrate", doc: {} })).toBeNull();
  });
});

describe("LegacyDeltaBuffer", () => {
  afterEach(() => vi.useRealTimers());

  it("keeps tenants and collections apart, and emits each once per window", () => {
    vi.useFakeTimers({ now: 0 });
    const emit = vi.fn();
    const buffer = new LegacyDeltaBuffer(emit);

    buffer.add("rhys", "create", { colName: "entries", doc: { _id: "a", sgv: 100, date: 1 } });
    buffer.add("other", "create", { colName: "entries", doc: { _id: "b", sgv: 110, date: 1 } });
    buffer.add("rhys", "create", { colName: "profiles", doc: { _id: "p" } });
    vi.advanceTimersByTime(LEGACY_DELTA_WINDOW_MS);
    buffer.add("rhys", "create", { colName: "entries", doc: { _id: "c", sgv: 120, date: 2 } });
    vi.advanceTimersByTime(LEGACY_DELTA_WINDOW_MS);

    expect(emit.mock.calls).toEqual([
      [
        "rhys",
        "entries",
        { delta: true, sgvs: [{ _id: "a", sgv: 100, date: 1, mills: 1, mgdl: 100 }] },
      ],
      [
        "other",
        "entries",
        { delta: true, sgvs: [{ _id: "b", sgv: 110, date: 1, mills: 1, mgdl: 110 }] },
      ],
      ["rhys", "profiles", { delta: true, profiles: [{ _id: "p" }] }],
      [
        "rhys",
        "entries",
        { delta: true, sgvs: [{ _id: "c", sgv: 120, date: 2, mills: 2, mgdl: 120 }] },
      ],
    ]);
  });

  const dose = (id: string, mills: number, insulin: number) => ({
    colName: "treatments",
    doc: { _id: id, mills, insulin },
  });
  const removal = (id: string) => ({ colName: "treatments", identifier: id, doc: { _id: id } });

  /** The treatments of the one delta `events` give. */
  function treatmentsAfter(...events: [StorageEventType, Payload][]) {
    vi.useFakeTimers({ now: 0 });
    const emit = vi.fn();
    const buffer = new LegacyDeltaBuffer(emit);
    for (const [eventType, event] of events) buffer.add("demo", eventType, event);
    vi.advanceTimersByTime(LEGACY_DELTA_WINDOW_MS);
    expect(emit).toHaveBeenCalledTimes(1);
    return emit.mock.calls[0][2].treatments;
  }

  it("sends a create and its update as one create with the last content", () => {
    // The update moves the dose earlier, so sorted apart it would come before its create.
    expect(treatmentsAfter(["create", dose("a", 5, 1)], ["update", dose("a", 2, 3)])).toEqual([
      { _id: "a", mills: 2, insulin: 3 },
    ]);
  });

  it("sends updates of one id as the last of them", () => {
    expect(treatmentsAfter(["update", dose("a", 5, 1)], ["update", dose("a", 5, 3)])).toEqual([
      { _id: "a", mills: 5, insulin: 3, action: "update" },
    ]);
  });

  it("sends a create after an update as a create", () => {
    expect(treatmentsAfter(["update", dose("a", 5, 1)], ["create", dose("a", 5, 3)])).toEqual([
      { _id: "a", mills: 5, insulin: 3 },
    ]);
  });

  it("keeps a field named action that the uploader set", () => {
    const doc = { _id: "a", mills: 5, action: "primed" };
    expect(treatmentsAfter(["create", { colName: "treatments", doc }])).toEqual([doc]);
  });

  it.each(["create", "update"] as const)(
    "sends a %s that is then removed as the removal",
    (eventType) => {
      expect(treatmentsAfter([eventType, dose("a", 5, 1)], ["delete", removal("a")])).toEqual([
        { _id: "a", action: "remove" },
      ]);
    }
  );

  it("drops an update that follows a removal", () => {
    expect(treatmentsAfter(["delete", removal("a")], ["update", dose("a", 5, 1)])).toEqual([
      { _id: "a", action: "remove" },
    ]);
  });

  it("sends a removal before the create that follows it, with the content of a later update", () => {
    expect(
      treatmentsAfter(
        ["delete", removal("a")],
        ["create", dose("a", 5, 1)],
        ["update", dose("a", 5, 3)]
      )
    ).toEqual([
      { _id: "a", action: "remove" },
      { _id: "a", mills: 5, insulin: 3 },
    ]);
  });

  it("folds each id by itself, oldest dose first", () => {
    expect(
      treatmentsAfter(
        ["create", dose("a", 5, 1)],
        ["create", dose("b", 3, 2)],
        ["update", dose("a", 5, 4)],
        ["update", dose("c", 1, 6)]
      )
    ).toEqual([
      { _id: "c", mills: 1, insulin: 6, action: "update" },
      { _id: "b", mills: 3, insulin: 2 },
      { _id: "a", mills: 5, insulin: 4 },
    ]);
  });

  describe("of a record older than the data a client holds", () => {
    const HOUR = 3_600_000;
    const DAY = 24 * HOUR;
    const NOW = Date.UTC(2026, 10, 14);

    /** The one delta an event of `doc`, sent `age` after its time, gives. */
    function deltaOf(eventType: StorageEventType, colName: string, age: number, doc: Payload) {
      vi.useFakeTimers({ now: NOW - LEGACY_DELTA_WINDOW_MS });
      const emit = vi.fn();
      const buffer = new LegacyDeltaBuffer(emit);
      buffer.add("demo", eventType, { colName, doc: { _id: "a", mills: NOW - age, ...doc } });
      vi.advanceTimersByTime(LEGACY_DELTA_WINDOW_MS);
      expect(emit).toHaveBeenCalledTimes(1);
      return emit.mock.calls[0][2] as Record<string, Payload[]>;
    }

    it.each([
      ["entries", "sgvs", { type: "sgv", sgv: 100 }, 2 * DAY],
      ["entries", "mbgs", { type: "mbg", mbg: 100 }, 2 * DAY],
      ["treatments", "treatments", { eventType: "Note" }, 60 * HOUR],
      ["treatments", "treatments", { eventType: "Site Change" }, 62 * DAY],
      ["treatments", "treatments", { eventType: "Insulin Change" }, 62 * DAY],
      ["treatments", "treatments", { eventType: "Pump Battery Change" }, 62 * DAY],
      ["treatments", "treatments", { eventType: "Sensor Start" }, 62 * DAY],
      ["treatments", "treatments", { eventType: "Sensor Change" }, 62 * DAY],
      ["treatments", "treatments", { eventType: "Sensor Stop" }, 62 * DAY],
      ["treatments", "treatments", { eventType: "Profile Switch" }, 372 * DAY],
    ])("names %s and holds nothing under %s for %j past %d ms", (colName, key, doc, heldFor) => {
      expect(deltaOf("create", colName, heldFor, doc)[key]).toHaveLength(1);
      expect(deltaOf("create", colName, heldFor + 1, doc)).toEqual({ delta: true, [key]: [] });
    });

    it.each([
      [{ duration: 24 * 60 * 5 + 1 }, 1],
      [{ duration: 24 * 60 * 5 }, 0],
      [{ durationType: "indefinite" }, 1],
    ])("keeps a treatment of five days ago while it still runs: %j", (doc, count) => {
      const delta = deltaOf("create", "treatments", 5 * DAY, {
        eventType: "Temporary Override",
        ...doc,
      });
      expect(delta.treatments).toHaveLength(count);
    });

    function sentFor(events: readonly (readonly [StorageEventType, Payload])[]): Payload[] {
      vi.useFakeTimers({ now: NOW });
      const emit = vi.fn();
      const buffer = new LegacyDeltaBuffer(emit);
      for (const [eventType, event] of events) buffer.add("demo", eventType, { ...event });
      vi.advanceTimersByTime(LEGACY_DELTA_WINDOW_MS);
      return emit.mock.calls.map(([, , delta]) => delta as Payload);
    }

    it("keeps a food and a profile of any age", () => {
      expect(deltaOf("create", "food", 900 * DAY, {}).food).toHaveLength(1);
      expect(deltaOf("create", "profiles", 900 * DAY, {}).profiles).toHaveLength(1);
    });

    it("sends an edit and a removal whatever the age", () => {
      const mills = NOW - 5 * DAY;
      expect(deltaOf("update", "treatments", 5 * DAY, { insulin: 1 }).treatments).toEqual([
        { _id: "a", mills, insulin: 1, action: "update" },
      ]);
      expect(deltaOf("delete", "treatments", 5 * DAY, {}).treatments).toEqual([
        { _id: "a", action: "remove", mills },
      ]);
    });

    it.each([
      ["devicestatus", { device: "phone" }, DAY + 1],
      ["entries", { type: "cal", slope: 1 }, 2 * DAY + 1],
    ])("sends no delta for an old %s: an empty list would clear", (colName, doc, age) => {
      vi.useFakeTimers({ now: NOW });
      const emit = vi.fn();
      const buffer = new LegacyDeltaBuffer(emit);
      buffer.add("demo", "create", {
        colName,
        doc: { _id: "a", mills: NOW + LEGACY_DELTA_WINDOW_MS - age, ...doc },
      });
      vi.advanceTimersByTime(LEGACY_DELTA_WINDOW_MS);
      expect(emit).not.toHaveBeenCalled();
    });

    it("keeps the key of a live V4 status beside an old one", () => {
      vi.useFakeTimers({ now: NOW });
      const emit = vi.fn();
      const buffer = new LegacyDeltaBuffer(emit);
      buffer.add("demo", "create", { colName: "device", recordType: "pumpSnapshot" });
      const doc = { _id: "a", mills: NOW - 5 * DAY };
      buffer.add("demo", "create", { colName: "devicestatus", doc });
      vi.advanceTimersByTime(LEGACY_DELTA_WINDOW_MS);
      expect(emit.mock.calls[0][2]).toEqual({ delta: true, devicestatus: null });
    });

    it.each([
      ["a native V4 status", "create", { colName: "device", recordType: "pumpSnapshot" }],
      ["a deleted status", "delete", { colName: "devicestatus", doc: { _id: "a", mills: NOW } }],
    ] as const)("names the key of %s without a list, which would clear", (_, eventType, event) => {
      expect(sentFor([[eventType, event]])).toEqual([{ delta: true, devicestatus: null }]);
    });

    it("sends the status that comes beside a native V4 one", () => {
      const doc = { _id: "a", mills: NOW };
      expect(
        sentFor([
          ["create", { colName: "device", recordType: "pumpSnapshot" }],
          ["create", { colName: "devicestatus", doc }],
        ])
      ).toEqual([{ delta: true, devicestatus: [doc] }]);
    });

    it.each([
      ["a native V4 calibration", "create", { colName: "glucose", recordType: "calibration" }],
      ["a deleted calibration", "delete", { colName: "entries", doc: { _id: "a", type: "cal" } }],
    ] as const)("leaves cals out for %s, and keeps the readings", (_, eventType, event) => {
      const reading = { _id: "r", sgv: 100, mills: NOW };
      expect(sentFor([[eventType, event]])).toEqual([]);
      expect(
        sentFor([
          [eventType, event],
          ["create", { colName: "entries", doc: reading }],
        ])
      ).toEqual([{ delta: true, sgvs: [{ ...reading, mgdl: 100 }] }]);
    });

    it("keeps a calibration for two days and a device status for one", () => {
      expect(deltaOf("create", "entries", 2 * DAY, { type: "cal" }).cals).toHaveLength(1);
      expect(deltaOf("create", "devicestatus", DAY, {}).devicestatus).toHaveLength(1);
    });

    it("sends the newer reading of a batch alone", () => {
      vi.useFakeTimers({ now: NOW });
      const emit = vi.fn();
      const buffer = new LegacyDeltaBuffer(emit);
      for (const [_id, age] of [
        ["new", 0],
        ["old", 3 * DAY],
      ] as const)
        buffer.add("demo", "create", {
          colName: "entries",
          doc: { _id, sgv: 100, mills: NOW - age },
        });
      vi.advanceTimersByTime(LEGACY_DELTA_WINDOW_MS);
      expect(emit.mock.calls[0][2].sgvs).toEqual([expect.objectContaining({ _id: "new" })]);
    });
  });

  it("emits nothing once cleared", () => {
    vi.useFakeTimers({ now: 0 });
    const emit = vi.fn();
    const buffer = new LegacyDeltaBuffer(emit);

    buffer.add("rhys", "create", { colName: "entries", doc: { _id: "a", sgv: 100, date: 1 } });
    buffer.clear();
    vi.advanceTimersByTime(LEGACY_DELTA_WINDOW_MS);

    expect(emit).not.toHaveBeenCalled();
  });
});
