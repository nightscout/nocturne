import { describe, it, expect } from "vitest";
import type { ApsSnapshot } from "#lib/api/index.js";
import { apsSnapshotToPrediction } from "./aps-snapshot-to-prediction.js";

const snapshot = (over: Partial<ApsSnapshot> = {}) =>
  ({
    mills: 1_700_000_000_000,
    predictedDefaultJson: "[100,110]",
    currentBg: 100,
    eventualBg: 90,
    iob: 1.5,
    cob: 12,
    ...over,
  }) as ApsSnapshot;

describe("apsSnapshotToPrediction", () => {
  it("carries the values the snapshot recorded", () => {
    const data = apsSnapshotToPrediction(snapshot())!;

    expect(data).toMatchObject({
      currentBg: 100,
      eventualBg: 90,
      iob: 1.5,
      cob: 12,
    });
  });

  it.each([true, undefined])(
    "marks a forecast from a reading past the sensor's range: %s",
    (mark) => {
      expect(apsSnapshotToPrediction(snapshot({ forecastIsEstimate: mark }))!.isEstimate).toBe(
        mark ?? false
      );
    }
  );

  it("keeps a recorded zero as zero", () => {
    const data = apsSnapshotToPrediction(snapshot({ iob: 0, cob: 0 }))!;

    expect(data.iob).toBe(0);
    expect(data.cob).toBe(0);
  });

  it("reads a value the snapshot did not record as unknown, not zero", () => {
    const data = apsSnapshotToPrediction(
      snapshot({
        currentBg: undefined,
        eventualBg: undefined,
        iob: undefined,
        cob: undefined,
      })
    )!;

    expect(data.currentBg).toBeNull();
    expect(data.eventualBg).toBeNull();
    expect(data.iob).toBeNull();
    expect(data.cob).toBeNull();
  });

  it("stamps the prediction with the snapshot's own time and draws the curve from its start", () => {
    const data = apsSnapshotToPrediction(
      snapshot({
        mills: 1_700_000_000_000,
        predictedStartMills: 1_700_000_300_000,
        sensitivityRatio: 1.1,
      })
    )!;

    expect(data.timestamp.getTime()).toBe(1_700_000_000_000);
    expect(data.sensitivityRatio).toBe(1.1);
    expect(data.curves.main).toEqual([
      { timestamp: 1_700_000_300_000, value: 100 },
      { timestamp: 1_700_000_600_000, value: 110 },
    ]);
    expect(data.curves.iobOnly).toEqual([]);
  });

  it("has no delta, which snapshots do not store", () => {
    expect(apsSnapshotToPrediction(snapshot())!.delta).toBeNull();
  });
});
