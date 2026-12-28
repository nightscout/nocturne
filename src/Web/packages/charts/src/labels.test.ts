import { describe, expect, it } from "vitest";
import { deserializeChartLabels, serializeChartLabels, type ChartLabels } from "./labels.js";

const words = {
  glucose: "Glukose",
} as const;

function labels(): ChartLabels {
  const strings = new Proxy({}, { get: (_, key) => `word:${String(key)}` });
  return {
    ...(strings as Record<string, string>),
    ...words,
    insulinAmount: (units) => `${units} E`,
    carbAmount: (grams) => `${grams} g KH`,
    fluidAmount: (milliliters) => `${milliliters} ml`,
    basalRate: (rate) => `${rate} E/h`,
    basalCountedByBolus: (units, time) => `Bolus ${units} E um ${time}`,
    noteFrom: (author) => `Note from ${author}`,
    basalInjection: (units, name) => `${units} E ${name ?? ""}`,
    rangeLimits: (low, high) => `${low}–${high}`,
    target: (range) => `Ziel ${range}`,
    alarms: (count) => (count === 1 ? "1 Alarm" : `${count} Alarme`),
    scheduledTrackers: (count) => `${count} Tracker`,
    mealPeriod: (period) => `Mahlzeit ${period}`,
    deviceEvent: (type) => `Gerät ${type}`,
    systemEvent: (type) => `System ${type}`,
    spanCategory: (category) => `Aktivität ${category}`,
    spanState: (state) => `Zustand ${state}`,
    spanStateAge: (state, age) => `${state}, ${age}`,
  } as ChartLabels;
}

describe("chart labels as data", () => {
  it("come back from plain data with the words and the filled templates of the original", () => {
    const original = labels();
    const data = JSON.parse(JSON.stringify(serializeChartLabels(original)));

    const copy = deserializeChartLabels(data);

    expect(copy.glucose).toBe("Glukose");
    expect(copy.bolus).toBe(original.bolus);
    expect(copy.insulinAmount("4.5")).toBe("4.5 E");
    expect(copy.carbAmount("45")).toBe("45 g KH");
    expect(copy.fluidAmount("250")).toBe("250 ml");
    expect(copy.rangeLimits("70", "180")).toBe("70–180");
    expect(copy.alarms(1)).toBe("1 Alarm");
    expect(copy.alarms(3)).toBe("3 Alarme");
    expect(copy.mealPeriod("Lunch")).toBe("Mahlzeit Lunch");
    expect(copy.deviceEvent("PodChange")).toBe("Gerät PodChange");
    expect(copy.systemEvent("Info")).toBe("System Info");
    expect(copy.spanCategory("Travel")).toBe("Aktivität Travel");
    expect(copy.spanState("EaseOff")).toBe("Zustand EaseOff");
    expect(copy.spanState("Nap")).toBe("Zustand Nap");
    expect(copy.noteFrom("Anna")).toBe("Note from Anna");
    expect(copy.basalCountedByBolus("5", "14:05")).toBe("Bolus 5 E um 14:05");
    expect(copy.spanStateAge("Schlaf", "vor 3 Std.")).toBe("Schlaf, vor 3 Std.");
  });

  it("keep a span state that is its source's own words", () => {
    const copy = deserializeChartLabels(serializeChartLabels(labels()));

    expect(copy.spanState("Exercise (Timed)")).toBe("Exercise (Timed)");
  });
});
