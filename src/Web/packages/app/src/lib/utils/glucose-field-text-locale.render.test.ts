import { afterAll, beforeAll, describe, expect, it } from "vitest";
import { GlucoseStatus, SensorRangeSide } from "@nocturne/api-client";
import { renderInLanguage } from "#lib/test-fixtures/render-in-language.js";
import { seedCatalogue } from "#lib/test-stubs/catalogue-seed.js";
import { glucoseFieldText } from "./glucose-field-text.svelte.js";

const now = Date.UTC(2026, 5, 14, 9, 30);

const detail = (direction: string, outsideSensorRange?: SensorRangeSide) =>
  renderInLanguage("de", {
    read: () =>
      glucoseFieldText({
        glucose: {
          value: 39,
          mills: now,
          status: GlucoseStatus.UrgentLow,
          direction,
          bgDelta: null,
          outsideSensorRange,
          readFailed: false,
          readRefused: false,
        },
        units: "mg/dl",
        loading: false,
        stale: false,
        disconnected: false,
        now,
        battery: null,
      }).detail,
  });

let restore: () => void;

// The transform swaps every capitalised literal for its translation, also one that is compared.
beforeAll(async () => {
  restore = await seedCatalogue([
    { text: "Below", de: "Unterhalb" },
    { text: "None", de: "Keine" },
    { text: "Below the sensor range", de: "Unter dem Sensorbereich" },
    { text: "Above the sensor range", de: "Ueber dem Sensorbereich" },
    { text: "trend unknown", de: "Trend unbekannt" },
  ]);
}, 120_000);

afterAll(() => restore());

describe("the text of the glucose field under the production translation transform", () => {
  it.each([
    [SensorRangeSide.Below, "Unter dem Sensorbereich"],
    [SensorRangeSide.Above, "Ueber dem Sensorbereich"],
  ])("says that a reading is %s the sensor's range", async (side, words) => {
    expect(await detail("SingleDown", side)).toBe(words);
  });

  it.each(["", "NONE", "NOT COMPUTABLE"])(
    "says what is unknown for the trend %o",
    async (direction) => {
      expect(await detail(direction)).toBe("Trend unbekannt");
    }
  );
});
