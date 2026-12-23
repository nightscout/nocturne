import { render } from "vitest-browser-svelte";
import { afterEach, describe, expect, it, vi } from "vitest";
import { WrappedSlideKind, type WrappedSlide } from "@nocturne/api-client";
import { illustrations } from "#lib/stores/illustrations.svelte.js";
import Crew from "./Crew.svelte";
import { PAYLOADS } from "./slide-payloads.fixtures.js";

const slide = {
  kind: WrappedSlideKind.Crew,
  ...PAYLOADS[WrappedSlideKind.Crew],
} as WrappedSlide;
const props = {
  entry: { type: "slide" as const, chapter: "Crew" as const, seconds: 7, slide },
  story: { year: 2026 },
};
const discs = () => [...document.querySelectorAll<HTMLImageElement>("img.disc")];

afterEach(() => {
  illustrations.current = "animated";
});

describe("the crew slide", () => {
  it("paints a disc of its own behind each person's initial", async () => {
    await render(Crew, { props });
    await vi.waitFor(() => expect(discs().every((disc) => disc.naturalWidth > 0)).toBe(true));
    expect(new Set(discs().map((disc) => disc.src)).size).toBe(slide.crew!.people!.length);
    expect(discs()[0]!.offsetWidth).toBe(72);
  });

  it("paints none with illustrations off", async () => {
    illustrations.current = "off";
    await render(Crew, { props });
    expect(discs()).toHaveLength(0);
    expect(document.body.textContent).toContain("Alex Moreno");
  });
});
