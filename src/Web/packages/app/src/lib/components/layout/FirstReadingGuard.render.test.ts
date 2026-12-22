import { describe, expect, it } from "vitest";
import { render } from "svelte/server";
import FirstReadingGuard from "./FirstReadingGuard.svelte";

describe("FirstReadingGuard", () => {
  it("dates the document's reading in its head", () => {
    const reading = { type: "sgv", mills: 1_000, sgv: 104, served: {}, servedAt: 2_000 };

    const { head } = render(FirstReadingGuard, { props: { reading } });

    expect(head).toContain('<meta name="reading-served-at" content="2000"/>');
  });

  it("dates nothing without a reading", () => {
    expect(render(FirstReadingGuard, { props: { reading: null } }).head).not.toContain("<meta");
  });
});
