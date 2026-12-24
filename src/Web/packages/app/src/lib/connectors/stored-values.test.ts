import { describe, expect, it } from "vitest";
import { storedValues } from "./stored-values.js";

describe("storedValues", () => {
  it("sets the extra fields of the upload apart from the record's own values", () => {
    const stored = storedValues({ mgdl: 142, additionalProperties: { rawbg: 7 } });

    expect(JSON.parse(stored.values)).toEqual({ mgdl: 142 });
    expect(JSON.parse(stored.extra!)).toEqual({ rawbg: 7 });
  });

  it("leaves out fields that hold nothing, and keeps a zero and a false", () => {
    const stored = storedValues({ delta: null, noise: undefined, insulin: 0, automatic: false });

    expect(JSON.parse(stored.values)).toEqual({ insulin: 0, automatic: false });
    expect(stored.extra).toBeNull();
  });

  it("has no extra fields when the upload had none", () => {
    expect(storedValues({ mgdl: 1, additionalProperties: {} }).extra).toBeNull();
    expect(storedValues({ mgdl: 1, additionalProperties: null }).extra).toBeNull();
  });

  it("opens the loop's own JSON, and keeps other text as it is", () => {
    const stored = storedValues({
      loopJson: '{"iob":{"iob":1.2}}',
      predictedIobJson: "[100,101]",
      device: "[phone",
      text: "3",
    });

    expect(JSON.parse(stored.values)).toEqual({
      loopJson: { iob: { iob: 1.2 } },
      predictedIobJson: [100, 101],
      device: "[phone",
      text: "3",
    });
  });
});
