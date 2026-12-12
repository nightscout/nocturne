import { describe, expect, it } from "vitest";
import {
  CUSTOM_CATEGORY,
  decodePackingEntries,
  encodePackingEntries,
  packingCategoryText,
  packingItemText,
  readablePackingEntries,
  type PackingNames,
} from "./packing-link";
import { encodeBase64Utf8 } from "#lib/utils/index.js";

const german: PackingNames = {
  category: (id) => ({ insulin: "Insulin", testing: "Testen" })[id],
  item: (id) => ({ "test-strips": "Teststreifen" })[id],
};

const param = (payload: unknown) => encodeURIComponent(encodeBase64Utf8(JSON.stringify(payload)));

describe("packing link", () => {
  it("carries ids and no text for a catalogue item, and reads them back", () => {
    const entries = [{ c: "testing", i: "test-strips", q: 3, p: 1 as const }];
    const encoded = encodePackingEntries(entries);

    expect(JSON.parse(atob(encoded))).toEqual([{ c: "testing", i: "test-strips", q: 3, p: 1 }]);
    expect(decodePackingEntries(encoded)).toEqual(entries);
  });

  it("shows a catalogue item in the language of the reader, not of the sender", () => {
    const [entry] = decodePackingEntries(param([{ c: "testing", i: "test-strips", q: 3 }]));

    expect(packingCategoryText(entry, german)).toBe("Testen");
    expect(packingItemText(entry, german)).toBe("Teststreifen");
  });

  it("still reads a link made before ids existed, and shows its text as it is", () => {
    const [entry] = decodePackingEntries(param([{ c: "Testing", l: "Test strips", q: 2, p: 1 }]));

    expect(packingCategoryText(entry, german)).toBe("Testing");
    expect(packingItemText(entry, german)).toBe("Test strips");
    expect(entry.p).toBe(1);
  });

  it("shows the text a person typed in place of the catalogue's name", () => {
    const [entry] = decodePackingEntries(
      param([{ c: "testing", i: "test-strips", l: "Strips for the pump", q: 1 }])
    );

    expect(packingItemText(entry, german)).toBe("Strips for the pump");
  });

  it("shows nothing for an item id the catalogue does not know", () => {
    const entries = decodePackingEntries(
      param([
        { c: "testing", i: "retired-item", q: 1 },
        { c: "testing", i: "test-strips", q: 1 },
      ])
    );

    expect(packingItemText(entries[0], german)).toBeUndefined();
    expect(readablePackingEntries(entries, german)).toEqual([entries[1]]);
  });

  it.each([
    ["no parameter", null],
    ["an empty parameter", ""],
    ["text that is not base64", "%%%"],
    ["base64 that is not JSON", encodeURIComponent(encodeBase64Utf8("not json"))],
    ["JSON that is not a list", param({ c: "testing", i: "test-strips", q: 1 })],
  ])("reads %s as an empty list", (_name, value) => {
    expect(decodePackingEntries(value)).toEqual([]);
  });

  it("drops a row that has no category, quantity or item, and keeps the rest", () => {
    const entries = decodePackingEntries(
      param([
        { i: "test-strips", q: 1 },
        { c: "testing", i: "test-strips" },
        { c: "testing", q: 1 },
        null,
        "text",
        { c: "testing", i: "test-strips", q: 2 },
      ])
    );

    expect(entries.map((entry) => entry.q)).toEqual([2]);
  });

  it("reads the category text a link made before ids existed holds for a custom row as the custom category", () => {
    const entries = decodePackingEntries(
      param([
        { c: "Custom", l: "Glucose gel", q: 1 },
        { c: CUSTOM_CATEGORY, l: "Spare needles", q: 1 },
        { c: "Testing", l: "Test strips", q: 1 },
      ])
    );

    expect(entries.map((entry) => entry.c)).toEqual([CUSTOM_CATEGORY, CUSTOM_CATEGORY, "Testing"]);
  });
});
