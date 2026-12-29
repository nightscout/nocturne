import { describe, it, expect, afterEach, vi } from "vitest";
import { untrack } from "svelte";
import { glucoseUnits, type GlucoseUnits } from "#lib/stores/appearance-store.svelte.js";
import {
  BasalDeliveryOrigin,
  createStaticChartView,
  MissingTherapySetting,
  type ChartDataView,
  type SeriesFinders,
} from "@nocturne/charts";
import { transformChartData } from "@nocturne/charts/core";
import type { EntryRecord } from "#lib/constants/entry-categories.js";
import { createPointInspection, type PointInspection } from "./point-inspection.svelte";

const no_context_finders: SeriesFinders = {
  findSeriesValue: () => undefined,
  findBasalValue: () => undefined,
  findNearbyBolus: () => undefined,
  findNearbyCarbs: () => undefined,
  findNearbyBgCheck: () => undefined,
  findNearbyFluid: () => undefined,
  findNearbyNotes: () => [],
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
  iobMissingSettings: () => [],
  cobMissingSettings: () => [],
  cobData: () => [],
  basalData: () => [],
  bolusMarkers: () => [],
  carbMarkers: () => [],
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
        ? createPointInspection(no_context_finders, series_data, units)
        : createPointInspection(no_context_finders, series_data);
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
            findNearbyGlucose: () => nearest,
            findPreviousGlucose: (time) => {
              asked.push(time);
              return undefined;
            },
          },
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
  function inspect_glucose_only(offersMore?: (time: Date) => boolean): PointInspection {
    let inspection!: PointInspection;
    cleanups.push(
      $effect.root(() => {
        inspection = createPointInspection(no_context_finders, series_data, undefined, offersMore);
      })
    );
    inspection.inspect(new Date("2026-01-01T12:00:00Z"), { sgv: 120, color: "green" });
    return inspection;
  }

  it("opens the glucose view directly at a point with only glucose to inspect", () => {
    expect(inspect_glucose_only().activeDialog).toBe("glucose");
  });

  it("opens the picker there when the picker offers more than inspection", () => {
    const offers_more = vi.fn(() => true);

    expect(inspect_glucose_only(offers_more).activeDialog).toBe("picker");
    expect(offers_more).toHaveBeenCalledWith(new Date("2026-01-01T12:00:00Z"));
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
        inspection = createPointInspection(finders, series_data, units);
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
    iobMissingSettings: MissingTherapySetting[]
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
        inspection = createPointInspection(finders, {
          ...series_data,
          iobData: () => [at],
          iobMissingSettings: () => iobMissingSettings,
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
    const context = untrack(
      () => inspect_iob(null, [MissingTherapySetting.InsulinActionTime]).context
    );

    expect(context?.iob).toBeUndefined();
    expect(context?.iobMissingSettings).toEqual([MissingTherapySetting.InsulinActionTime]);
  });

  it("gives no reason for an unknown IOB the server gave none for", () => {
    expect(untrack(() => inspect_iob(null, []).context?.iobMissingSettings)).toEqual([]);
  });

  it("gives no reason beside an IOB that is known, even when another point's is not", () => {
    const context = untrack(
      () => inspect_iob(1.5, [MissingTherapySetting.InsulinActionTime]).context
    );

    expect(context?.iob).toBe(1.5);
    expect(context?.iobMissingSettings).toBeUndefined();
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
        inspection = createPointInspection(finders, {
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
            findNearbyGlucose: () => reading,
          },
          series_data
        );
      })
    );
    inspection.inspectFromTrack(new Date(0));

    expect(inspection.glucosePoint).toEqual({
      sgv: 120,
      color: "green",
      direction: "SingleUp",
      invalid: false,
    });
  });
});

describe("createPointInspection on a chart", () => {
  const FROM = Date.UTC(2026, 0, 6, 8, 0);
  const at = (minutes: number) => FROM + minutes * 60_000;
  const date = (minutes: number) => new Date(at(minutes));

  function chart(data: Partial<Parameters<typeof transformChartData>[0]>) {
    let inspection!: PointInspection;
    let view!: ChartDataView;
    cleanups.push(
      $effect.root(() => {
        view = createStaticChartView({
          data: transformChartData({
            maxBasalRate: 0,
            maxIob: 0,
            minIob: 0,
            maxCob: 0,
            iobSeries: [{ timestamp: at(300), value: 1.5 }],
            ...data,
          }),
          range: { from: date(0), to: date(360) },
        });
        inspection = createPointInspection(
          view.finders,
          { ...series_data, iobData: () => view.iobData, basalData: () => view.basalData },
          () => "mg/dl"
        );
      })
    );
    return inspection;
  }
  const preview = (inspection: PointInspection, type: string) =>
    untrack(() => inspection.pickerOptions).find((o) => o.type === type)?.preview;

  it.each([
    ["the last reading is 5 hours before", [{ time: at(0), sgv: 185 }]],
    ["the nearest reading is 5 minutes away", [{ time: at(295), sgv: 185 }]],
    ["there is no reading", []],
  ])("gives no glucose, and still what else is known, when %s", (_name, glucoseData) => {
    const inspection = chart({ glucoseData });

    inspection.inspectFromTrack(date(300));

    expect(inspection.glucosePoint).toBeNull();
    expect(inspection.context).toMatchObject({ iob: 1.5, previousGlucoseValue: undefined });
    expect(preview(inspection, "glucose")).toBe("No glucose reading at this time");
    expect(inspection.activeDialog).toBe("glucose");
  });

  it("gives no glucose for a reading without a value, and no change from one", () => {
    const inspection = chart({
      glucoseData: [
        { time: at(295), sgv: 110 },
        { time: at(300), sgv: 0 },
        { time: at(305), sgv: 112 },
      ],
    });

    inspection.inspectFromTrack(date(300));
    expect(inspection.glucosePoint).toBeNull();
    expect(inspection.context?.previousGlucoseValue).toBeUndefined();
    expect(preview(inspection, "glucose")).toBe("No glucose reading at this time");

    inspection.inspect(date(300), { sgv: 0, color: "" });
    expect(inspection.glucosePoint).toBeNull();

    inspection.inspectFromTrack(date(305));
    expect(preview(inspection, "glucose")).toBe("112 mg/dL");
    expect(inspection.context?.previousGlucoseValue).toBeUndefined();
  });

  it("gives a reading that is near", () => {
    const inspection = chart({ glucoseData: [{ time: at(296), sgv: 185 }] });

    inspection.inspectFromTrack(date(300));

    expect(preview(inspection, "glucose")).toBe("185 mg/dL");
  });

  it("gives the invalid reading that is nearest as a sensor error", () => {
    const inspection = chart({
      glucoseData: [{ time: at(296), sgv: 185 }],
      invalidGlucoseData: [{ time: at(299), sgv: 40 }],
    });

    inspection.inspectFromTrack(date(300));

    expect(preview(inspection, "glucose")).toBe("Sensor error, 40 mg/dL");
  });

  it("gives no change across a gap, and one between readings of a run", () => {
    const inspection = chart({
      glucoseGapLimitMinutes: 15,
      glucoseData: [
        { time: at(60), sgv: 100 },
        { time: at(240), sgv: 220, startsRun: true },
        { time: at(245), sgv: 225 },
      ],
    });

    inspection.inspect(date(240), { sgv: 220, color: "" });
    expect(inspection.context?.previousGlucoseValue).toBeUndefined();

    inspection.inspect(date(245), { sgv: 225, color: "" });
    expect(inspection.context).toMatchObject({
      previousGlucoseValue: 220,
      minutesSincePrevious: 5,
    });

    inspection.inspectFromTrack(date(248));
    expect(inspection.context?.minutesSincePrevious).toBe(5);
  });

  it("gives the rate and the mode that start at the time", () => {
    const inspection = chart({
      glucoseData: [{ time: at(0), sgv: 100 }],
      basalSeries: [
        { timestamp: at(0), rate: 0.8 },
        { timestamp: at(60), rate: 2 },
        { timestamp: at(120), rate: 0, origin: BasalDeliveryOrigin.Suspended },
      ],
      pumpModeSpans: [
        { startMills: at(0), endMills: at(120), state: "Automatic" },
        { startMills: at(120), endMills: at(180), state: "Suspended" },
      ],
    });

    inspection.inspectFromTrack(date(60));
    expect(preview(inspection, "delivery")).toBe("Automatic, 2.00 U/hr");

    inspection.inspectFromTrack(date(120));
    expect(preview(inspection, "delivery")).toBe("Suspended, 0.00 U/hr");
    expect(inspection.context?.basalOrigin).toBe("Suspended");
  });
});

describe("createPointInspection beside a loop's basal and a meal", () => {
  const at = new Date("2026-01-01T12:00:00Z");
  const inspect_with = (finders: Partial<SeriesFinders>) => {
    let inspection!: PointInspection;
    cleanups.push(
      $effect.root(() => {
        inspection = createPointInspection({ ...no_context_finders, ...finders }, series_data);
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

  it("gathers that the basal and the bolus there are one delivery", () => {
    const countedByBolus = { insulin: 5, time: at };
    const { context } = inspect_with({
      findBasalValue: <T>() => ({ rate: 2.5, origin: "ExtendedBolus", countedByBolus }) as T,
      findNearbyBolus: () => ({ time: at, insulin: 5, extendedPartInBasal: true }),
    });

    expect(context?.basalCountedByBolus).toEqual(countedByBolus);
    expect(context?.nearbyBolus?.extendedPartInBasal).toBe(true);
  });

  it("gathers the records of the bolus and the carbs there", () => {
    const { context } = inspect_with({
      findNearbyBolus: () => ({ time: at, insulin: 3, treatmentId: "meal", recordId: "b1" }),
      findNearbyCarbs: () => ({ time: at, carbs: 40, treatmentId: "meal", recordId: "c1" }),
    });

    expect(context).toMatchObject({
      nearbyBolus: { recordId: "b1" },
      nearbyCarbs: { recordId: "c1" },
    });
  });

  describe("opened for one entry", () => {
    const beside = { time: at, insulin: 9, recordId: "b9" };
    const markers = {
      bolusMarkers: () => [beside, { time: at, insulin: 3, recordId: "b1" }],
      carbMarkers: () => [{ time: at, carbs: 40, recordId: "c1" }],
    };
    function open(entry: EntryRecord) {
      let inspection!: PointInspection;
      cleanups.push(
        $effect.root(() => {
          inspection = createPointInspection(
            {
              ...no_context_finders,
              findNearbyBolus: () => beside,
              findNearbyCarbs: () => markers.carbMarkers()[0],
              findSeriesValue: <T>() => ({ value: 1.5 }) as T,
            },
            { ...series_data, ...markers }
          );
        })
      );
      inspection.inspectEntry({ entry, correlated: [] }, at);
      return inspection;
    }
    const mills = at.getTime();

    it("has the dose of that entry, not the nearest, with what else is known at its time", () => {
      const inspection = open({ kind: "bolus", data: { id: "b1", mills, insulin: 3 } });

      expect(inspection.activeDialog).toBe("treatment");
      expect(inspection.timestamp).toEqual(at);
      expect(inspection.context).toMatchObject({ iob: 1.5, nearbyBolus: { insulin: 3 } });
      expect(inspection.context?.nearbyCarbs).toBeUndefined();
    });

    it("has no dose and no carbs for an entry of another kind", () => {
      const { context } = open({ kind: "note", data: { id: "n1", mills } });

      expect(context?.nearbyBolus).toBeUndefined();
      expect(context?.nearbyCarbs).toBeUndefined();
    });

    it("drops the entry when a time is inspected, and when it closes", () => {
      const inspection = open({ kind: "note", data: { id: "n1", mills } });
      inspection.inspectFromTrack(at);
      expect(inspection.entry).toBeNull();

      inspection.inspectEntry({ entry: { kind: "note", data: {} }, correlated: [] }, at);
      inspection.close();
      expect(inspection.entry).toBeNull();
    });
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
