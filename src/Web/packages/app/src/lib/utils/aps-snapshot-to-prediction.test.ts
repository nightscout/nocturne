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

  const valuesOf = (curves: Partial<ApsSnapshot>) => {
    const { main, iobOnly, zeroTemp, cob, uam } = apsSnapshotToPrediction(snapshot(curves))!.curves;
    const values = (curve: typeof main) => curve.map((point) => point.value);
    return {
      main: values(main),
      iobOnly: values(iobOnly),
      zeroTemp: values(zeroTemp),
      cob: values(cob),
      uam: values(uam),
    };
  };

  it("draws each stored curve from its own values", () => {
    expect(
      valuesOf({
        predictedDefaultJson: "[100,101]",
        predictedIobJson: "[100,102]",
        predictedZtJson: "[100,103]",
        predictedCobJson: "[100,104]",
        predictedUamJson: "[100,105]",
      })
    ).toEqual({
      main: [100, 101],
      iobOnly: [100, 102],
      zeroTemp: [100, 103],
      cob: [100, 104],
      uam: [100, 105],
    });
  });

  it("takes the IOB curve as the main one when the snapshot has no default curve", () => {
    expect(
      valuesOf({
        predictedDefaultJson: undefined,
        predictedIobJson: "[100,102]",
        predictedCobJson: "[100,104]",
      })
    ).toEqual({ main: [100, 102], iobOnly: [100, 102], zeroTemp: [], cob: [100, 104], uam: [] });
  });

  it("has no delta, which snapshots do not store", () => {
    expect(apsSnapshotToPrediction(snapshot())!.delta).toBeNull();
  });
});
