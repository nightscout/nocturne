import { describe, it, expect, afterEach } from "vitest";
import { untrack } from "svelte";
import { glucoseUnits, type GlucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import { MissingTherapySetting, type SeriesFinders } from "@nocturne/charts";
import { createPointInspection, type PointInspection } from "./point-inspection.svelte";

const no_context_finders: SeriesFinders = {
  findSeriesValue: () => undefined,
  findBasalValue: () => undefined,
  findNearbyBolus: () => undefined,
  findNearbyCarbs: () => undefined,
  findNearbyBgCheck: () => undefined,
  findNearbyFluid: () => undefined,
  findNearbyInvalidGlucose: () => undefined,
  findNearbyGlucose: () => undefined,
  isInvalidReading: () => false,
  findNearbyDeviceEvent: () => undefined,
  findActivePumpMode: () => undefined,
  findActiveOverride: () => undefined,
  findActiveTemporaryTarget: () => undefined,
  findActiveProfile: () => undefined,
  findActiveActivities: () => [],
  findActiveTempBasal: () => undefined,
  findActiveBasalDelivery: () => undefined,
  findNearbySystemEvent: () => undefined,
  isStaleBasalTime: () => false,
  findPreviousGlucose: () => undefined,
};

const series_data = {
  iobData: () => [],
  noInsulinActionTime: () => false,
  cobMissingSettings: () => [],
  cobData: () => [],
  basalData: () => [],
};

const cleanups: (() => void)[] = [];

afterEach(() => {
  cleanups.splice(0).forEach((cleanup) => cleanup());
});

function inspect_at_120(units?: () => GlucoseUnits | undefined): PointInspection {
  let inspection!: PointInspection;
  cleanups.push(
    $effect.root(() => {
      inspection = units
        ? createPointInspection(no_context_finders, () => [], series_data, units)
        : createPointInspection(no_context_finders, () => [], series_data);
    })
  );
  inspection.inspect(new Date("2026-01-01T12:00:00Z"), { sgv: 120, color: "green" });
  return inspection;
}

describe("createPointInspection past the sensor's range", () => {
  const at = new Date("2026-01-01T12:00:00Z");
  const reading = (side?: string) => ({ sgv: 401, color: "red", outsideSensorRange: side });

  it.each([
    ["Above", "Above", undefined],
    [undefined, "Above", undefined],
    ["Above", undefined, undefined],
    [undefined, undefined, 401],
  ])("knows a change only between two measured readings (%s, %s)", (before, now, previous) => {
    let inspection!: PointInspection;
    cleanups.push(
      $effect.root(() => {
        inspection = createPointInspection(
          { ...no_context_finders, findPreviousGlucose: () => ({ time: at, ...reading(before) }) },
          () => [],
          series_data,
          () => "mg/dl"
        );
      })
    );

    inspection.inspect(at, reading(now));

    expect(inspection.context?.previousGlucoseValue).toBe(previous);
    expect(untrack(() => inspection.pickerOptions)[0].preview).toBe(now ? "HIGH" : "401 mg/dL");
  });
});

describe("createPointInspection from another track", () => {
  it("inspects the reading nearest the time, with its side and the reading before it", () => {
    const at = (minutes: number) => new Date(Date.UTC(2026, 0, 1, 12, minutes));
    const nearest = { time: at(10), sgv: 401, color: "red", outsideSensorRange: "Above" };
    const asked: Date[] = [];
    let inspection!: PointInspection;
    cleanups.push(
      $effect.root(() => {
        inspection = createPointInspection(
          {
            ...no_context_finders,
            findSeriesValue: ((series: unknown[]) => series[0]) as SeriesFinders["findSeriesValue"],
            findPreviousGlucose: (time) => {
              asked.push(time);
              return undefined;
            },
          },
          () => [nearest],
          series_data
        );
      })
    );

    inspection.inspectFromTrack(at(12));

    expect(inspection.glucosePoint?.outsideSensorRange).toBe("Above");
    expect(asked).toEqual([at(10)]);
  });
});

describe("createPointInspection glucose preview", () => {
  it("previews the reading in the units it is given, not the viewer's", () => {
    glucoseUnits.current = "mg/dl";
    const inspection = inspect_at_120(() => "mmol");

    const glucose_option = untrack(() => inspection.pickerOptions).find(
      (o) => o.type === "glucose"
    );
    expect(glucose_option?.preview).toBe("6.7 mmol/L");
  });

  it("previews the reading in the viewer's units when given none", () => {
    glucoseUnits.current = "mmol";
    const inspection = inspect_at_120();

    const glucose_option = untrack(() => inspection.pickerOptions).find(
      (o) => o.type === "glucose"
    );
    expect(glucose_option?.preview).toBe("6.7 mmol/L");

    glucoseUnits.current = "mg/dl";
    const mgdl_option = untrack(() => inspect_at_120().pickerOptions).find(
      (o) => o.type === "glucose"
    );
    expect(mgdl_option?.preview).toBe("120 mg/dL");
  });
});

describe("createPointInspection in a basal gap", () => {
  const in_gap = (shared: boolean) => {
    let inspection!: PointInspection;
    cleanups.push(
      $effect.root(() => {
        inspection = createPointInspection(
          {
            ...no_context_finders,
            findBasalValue: <T>() => ({ timestamp: 0, origin: "Unknown" }) as T,
            findActiveBasalDelivery: () => ({
              id: "d",
              startTime: new Date(0),
              displayStart: new Date(0),
              displayEnd: new Date(1),
              endTime: null,
              rate: 1.5,
              fillColor: "",
              strokeColor: "",
            }),
          },
          () => [],
          series_data,
          undefined,
          undefined,
          () => shared
        );
      })
    );
    inspection.inspect(new Date("2026-01-01T12:00:00Z"), { sgv: 120, color: "green" });
    return inspection;
  };

  it.each([
    [false, "No basal schedule"],
    [true, "Basal not known"],
  ])("offers the delivery with no rate, on a share: %s", (shared, preview) => {
    const inspection = in_gap(shared);

    expect(untrack(() => inspection.context)?.basalRate).toBeUndefined();
    expect(untrack(() => inspection.context)?.basalOrigin).toBe("Unknown");
    const delivery = untrack(() => inspection.pickerOptions).find((o) => o.type === "delivery");
    expect(delivery?.preview).toBe(preview);
  });
});

describe("createPointInspection invalid reading", () => {
  it("previews an invalid reading as a sensor error, with no delta from the reading before it", () => {
    glucoseUnits.current = "mg/dl";
    let inspection!: PointInspection;
    cleanups.push(
      $effect.root(() => {
        inspection = createPointInspection(
          {
            ...no_context_finders,
            findPreviousGlucose: () => ({ time: new Date(), sgv: 118, color: "" }),
          },
          () => [],
          series_data,
          undefined,
          () => true
        );
      })
    );

    inspection.inspect(new Date("2026-01-01T12:00:00Z"), { sgv: 40, color: "red", invalid: true });

    const glucose_option = untrack(() => inspection.pickerOptions).find(
      (o) => o.type === "glucose"
    );
    expect(glucose_option?.preview).toBe("Sensor error, 40 mg/dL");
    expect(untrack(() => inspection.context)?.previousGlucoseValue).toBeUndefined();
  });
});

describe("createPointInspection dialog choice", () => {
  function inspect_glucose_only(alwaysPick?: () => boolean): PointInspection {
    let inspection!: PointInspection;
    cleanups.push(
      $effect.root(() => {
        inspection = createPointInspection(
          no_context_finders,
          () => [],
          series_data,
          undefined,
          alwaysPick
        );
      })
    );
    inspection.inspect(new Date("2026-01-01T12:00:00Z"), { sgv: 120, color: "green" });
    return inspection;
  }

  it("opens the glucose view directly at a point with only glucose to inspect", () => {
    expect(inspect_glucose_only().activeDialog).toBe("glucose");
  });

  it("opens the picker there when the picker offers more than inspection", () => {
    expect(inspect_glucose_only(() => true).activeDialog).toBe("picker");
  });
});

describe("createPointInspection nearby BG check", () => {
  const check = { time: new Date("2026-01-01T12:02:00Z"), glucose: 140 };

  function inspect_with_check(
    units?: () => GlucoseUnits | undefined,
    near = true
  ): PointInspection {
    let inspection!: PointInspection;
    const finders = {
      ...no_context_finders,
      findNearbyBgCheck: () => (near ? check : undefined),
    };
    cleanups.push(
      $effect.root(() => {
        inspection = createPointInspection(finders, () => [], series_data, units);
      })
    );
    inspection.inspect(new Date("2026-01-01T12:00:00Z"), {
      sgv: 120,
      color: "green",
    });
    return inspection;
  }

  it("gathers the check and opens the picker, which has nothing else to offer there", () => {
    const inspection = inspect_with_check();

    expect(inspection.context?.nearbyBgCheck).toEqual({
      glucose: 140,
      glucoseType: undefined,
    });
    expect(inspection.activeDialog).toBe("picker");
  });

  it("writes the reading in the units it is given, not the viewer's", () => {
    glucoseUnits.current = "mg/dl";
    const inspection = inspect_with_check(() => "mmol");

    expect(untrack(() => inspection.bgCheckSummary)).toBe("7.8 mmol/L");
  });

  it("has no summary, and opens the glucose view, where no check is near", () => {
    const inspection = inspect_with_check(undefined, false);

    expect(inspection.context?.nearbyBgCheck).toBeUndefined();
    expect(untrack(() => inspection.bgCheckSummary)).toBeNull();
    expect(inspection.activeDialog).toBe("glucose");
  });
});

describe("createPointInspection IOB reason", () => {
  function inspect_iob(
    iob: number | null | undefined,
    noInsulinActionTime: boolean
  ): PointInspection {
    const at = { time: new Date("2026-01-01T12:00:00Z"), value: iob ?? null };
    const finders: SeriesFinders = {
      ...no_context_finders,
      findSeriesValue: (<T>(data: T[]) =>
        iob === undefined || data.length === 0
          ? undefined
          : at) as SeriesFinders["findSeriesValue"],
    };
    let inspection!: PointInspection;
    cleanups.push(
      $effect.root(() => {
        inspection = createPointInspection(finders, () => [], {
          ...series_data,
          iobData: () => [at],
          noInsulinActionTime: () => noInsulinActionTime,
        });
      })
    );
    inspection.inspect(new Date("2026-01-01T12:00:00Z"), {
      sgv: 120,
      color: "green",
    });
    return inspection;
  }

  it("says why an unknown IOB is unknown, when the server does", () => {
    const context = untrack(() => inspect_iob(null, true).context);

    expect(context?.iob).toBeUndefined();
    expect(context?.noInsulinActionTime).toBe(true);
  });

  it("gives no reason for an unknown IOB the server gave none for", () => {
    expect(untrack(() => inspect_iob(null, false).context?.noInsulinActionTime)).toBe(false);
  });

  it("gives no reason beside an IOB that is known, even when another point's is not", () => {
    const context = untrack(() => inspect_iob(1.5, true).context);

    expect(context?.iob).toBe(1.5);
    expect(context?.noInsulinActionTime).toBe(false);
  });
});

describe("createPointInspection COB reason", () => {
  function inspect_cob(
    cob: number | null | undefined,
    missing: MissingTherapySetting[]
  ): PointInspection {
    const at = { time: new Date("2026-01-01T12:00:00Z"), value: cob ?? null };
    const finders: SeriesFinders = {
      ...no_context_finders,
      findSeriesValue: (<T>(data: T[]) =>
        cob === undefined || data.length === 0
          ? undefined
          : at) as SeriesFinders["findSeriesValue"],
    };
    let inspection!: PointInspection;
    cleanups.push(
      $effect.root(() => {
        inspection = createPointInspection(finders, () => [], {
          ...series_data,
          cobData: () => [at],
          cobMissingSettings: () => missing,
        });
      })
    );
    inspection.inspect(new Date("2026-01-01T12:00:00Z"), {
      sgv: 120,
      color: "green",
    });
    return inspection;
  }

  it("says why an unknown COB is unknown, when the server does", () => {
    const context = untrack(() => inspect_cob(null, [MissingTherapySetting.CarbRatio]).context);

    expect(context?.cob).toBeUndefined();
    expect(context?.cobMissingSettings).toEqual([MissingTherapySetting.CarbRatio]);
  });

  it("gives no reason for an unknown COB the server gave none for", () => {
    expect(untrack(() => inspect_cob(null, []).context?.cobMissingSettings)).toEqual([]);
  });

  it("gives no reason beside a COB that is known, even when another point's is not", () => {
    const context = untrack(() => inspect_cob(12, [MissingTherapySetting.CarbRatio]).context);

    expect(context?.cob).toBe(12);
    expect(context?.cobMissingSettings).toBeUndefined();
  });
});

describe("createPointInspection preview of the delivery", () => {
  it.each([
    ["EaseOff", "Ease off, 0.80 U/hr"],
    [undefined, "Basal, 0.80 U/hr"],
  ])("words the pump mode %s", (state, preview) => {
    const span = {
      state,
      startTime: new Date(0),
      endTime: null,
      color: "",
      displayStart: new Date(0),
      displayEnd: new Date(0),
    };
    let inspection!: PointInspection;
    cleanups.push(
      $effect.root(() => {
        inspection = createPointInspection(
          {
            ...no_context_finders,
            findActivePumpMode: () => span,
            findBasalValue: (() => ({ rate: 0.8 })) as unknown as SeriesFinders["findBasalValue"],
          },
          () => [],
          series_data
        );
      })
    );
    inspection.inspect(new Date("2026-01-01T12:00:00Z"), { sgv: 120, color: "green" });

    const delivery = untrack(() => inspection.pickerOptions).find((o) => o.type === "delivery");
    expect(delivery?.preview).toBe(preview);
  });
});

describe("createPointInspection from another track", () => {
  it("inspects the nearest reading with its direction", () => {
    const reading = { time: new Date(0), sgv: 120, color: "green", direction: "SingleUp" };
    let inspection!: PointInspection;
    cleanups.push(
      $effect.root(() => {
        inspection = createPointInspection(
          {
            ...no_context_finders,
            findSeriesValue: ((series: unknown[]) =>
              series[0]) as unknown as SeriesFinders["findSeriesValue"],
          },
          () => [reading],
          series_data
        );
      })
    );
    inspection.inspectFromTrack(new Date(0));

    expect(inspection.glucosePoint).toEqual({ sgv: 120, color: "green", direction: "SingleUp" });
  });
});

describe("createPointInspection beside a loop's basal and a meal", () => {
  const at = new Date("2026-01-01T12:00:00Z");
  const inspect_with = (finders: Partial<SeriesFinders>) => {
    let inspection!: PointInspection;
    cleanups.push(
      $effect.root(() => {
        inspection = createPointInspection(
          { ...no_context_finders, ...finders },
          () => [],
          series_data
        );
      })
    );
    inspection.inspect(at, { sgv: 120, color: "green" });
    return inspection;
  };

  it("gathers the delivered rate and the schedule's rate, each as its own", () => {
    const { context } = inspect_with({
      findBasalValue: <T>() => ({ rate: 2, scheduledRate: 0.8, origin: "Algorithm" }) as T,
    });

    expect(context).toMatchObject({ basalRate: 2, scheduledBasalRate: 0.8 });
  });

  it("previews a meal with its insulin and its carbs", () => {
    const inspection = inspect_with({
      findNearbyBolus: () => ({ time: at, insulin: 3 }),
      findNearbyCarbs: () => ({ time: at, carbs: 40 }),
    });

    const treatment = untrack(() => inspection.pickerOptions).find((o) => o.type === "treatment");
    expect(treatment?.preview).toBe("3.00U + 40g");
  });

  it.each([true, false])("says whether the basal there is out of date: %s", (stale) => {
    expect(inspect_with({ isStaleBasalTime: () => stale }).context?.isStaleBasal).toBe(stale);
  });
});
