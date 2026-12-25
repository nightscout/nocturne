import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { isReferenceAnchor } from "./reference-anchors.js";

const descriptionsDir = fileURLToPath(
  new URL("../../../../../../../docs/api-descriptions", import.meta.url)
);

describe("isReferenceAnchor", () => {
  it.each(["nocturne/tag/guide-operator-usage", "nocturne/tag/syncing"])(
    "finds the page of %s",
    (id) => {
      expect(isReferenceAnchor(id, descriptionsDir)).toBe(true);
    }
  );

  it.each([
    ["a page that does not exist", "nocturne/tag/guide-removed"],
    ["a name Scalar would lowercase", "nocturne/tag/Syncing"],
    ["a page of another document", "nightscout/tag/guide-operator-usage"],
    ["a document that does not exist", "other/tag/guide-operator-usage"],
    ["the introduction, which is not a tag", "nocturne/tag/_introduction"],
    ["the README, which is in no document", "README.md/tag/README"],
    ["an id that names no page", "guide-operator-usage"],
  ])("refuses %s", (_, id) => {
    expect(isReferenceAnchor(id, descriptionsDir)).toBe(false);
  });
});
