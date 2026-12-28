import { describe, it, expect } from "vitest";
import type { GlucosePredictionResponse } from "@nocturne/api-client";
import { toPredictionData } from "./prediction-data.js";

const forecast = (over: Record<string, unknown> = {}) =>
  ({
    timestamp: "2026-12-01T10:00:00Z",
    intervalMinutes: 5,
    currentBg: 120,
    delta: 3,
    eventualBg: 140,
    iob: 2,
    cob: 20,
    predictions: { default: [120, 125] },
    ...over,
  }) as GlucosePredictionResponse;

describe("toPredictionData", () => {
  it("carries the scalars a reader may see", () => {
    const data = toPredictionData(forecast());

    expect(data).toMatchObject({
      currentBg: 120,
      delta: 3,
      eventualBg: 140,
      iob: 2,
      cob: 20,
    });
  });

  it("keeps a real zero as zero", () => {
    const data = toPredictionData(forecast({ delta: 0, iob: 0, cob: 0 }));

    expect(data).toMatchObject({ delta: 0, iob: 0, cob: 0 });
  });

  it("reads the glucose scalars the API withholds as unknown", () => {
    const data = toPredictionData(forecast({ currentBg: null, delta: null, eventualBg: null }));

    expect(data.currentBg).toBeNull();
    expect(data.delta).toBeNull();
    expect(data.eventualBg).toBeNull();
    expect(data.iob).toBe(2);
  });

  it("reads the treatment scalars the API withholds as unknown", () => {
    const data = toPredictionData(forecast({ iob: null, cob: null }));

    expect(data.iob).toBeNull();
    expect(data.cob).toBeNull();
    expect(data.currentBg).toBe(120);
  });

  it("starts each curve at the forecast's own time, with that curve's values", () => {
    const data = toPredictionData(
      forecast({
        predictions: {
          default: [120, 125],
          iobOnly: [120, 110],
          uam: [120, 160],
          cob: [120, 150],
          zeroTemp: [120, 90],
        },
      })
    );
    const curve = (second: number) => [
      { timestamp: Date.UTC(2026, 11, 1, 10, 0), value: 120 },
      { timestamp: Date.UTC(2026, 11, 1, 10, 5), value: second },
    ];

    expect(data.curves).toEqual({
      main: curve(125),
      iobOnly: curve(110),
      uam: curve(160),
      cob: curve(150),
      zeroTemp: curve(90),
    });
  });
});
