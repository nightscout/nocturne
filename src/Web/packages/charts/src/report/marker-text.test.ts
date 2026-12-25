import { describe, expect, it } from "vitest";
import { bgCheckText } from "./marks/marker-amount.js";
import type { ReportField } from "./types.js";

const bgCheck: ReportField = {
  name: "bgCheck",
  label: "BG check",
  kind: "number",
  unit: "mmol/L",
  marker: "bg_check",
};
const layer = (field: ReportField, unit = field.unit) => ({
  fields: [{ name: "offset", label: "Offset", kind: "offset" as const }, field],
  unit,
});
const english = { locale: "en", hour12: false };
const german = { locale: "de-DE", hour12: false };

describe("a BG check marker on a track of its own", () => {
  it("keeps its decimal in mmol/L, read from the layer's own field", () => {
    expect(bgCheckText(7.8, layer(bgCheck), english)).toBe("7.8");
    expect(bgCheckText(7.8, layer(bgCheck), german)).toBe("7,8");
  });

  it("writes whole mg/dL", () => {
    expect(bgCheckText(7.8, layer({ ...bgCheck, unit: "mg/dL" }), english)).toBe("8");
  });

  it("does not assume mg/dL when no field names a glucose unit", () => {
    expect(bgCheckText(7.8, layer({ ...bgCheck, unit: null }), german)).toBe("7,8");
  });
});
