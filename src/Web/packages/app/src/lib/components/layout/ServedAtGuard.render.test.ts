import { describe, expect, it } from "vitest";
import { render } from "svelte/server";
import ServedAtGuard from "./ServedAtGuard.svelte";

describe("ServedAtGuard", () => {
  it("dates the document in its head", () => {
    const { head } = render(ServedAtGuard, { props: { servedAt: 2_000 } });

    expect(head).toContain('<meta name="served-at" content="2000"/>');
  });

  it("dates nothing on a page that serves no values", () => {
    expect(render(ServedAtGuard, { props: { servedAt: undefined } }).head).not.toContain("<meta");
  });
});
