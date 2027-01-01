import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, expect, it } from "vitest";
import type { Component } from "svelte";
import { WrappedSlideKind, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
import Nights from "./Nights.svelte";
import Numbers from "./Numbers.svelte";
import Odd from "./Odd.svelte";
import { PAYLOADS } from "./slide-payloads.fixtures.js";
import type { SlideEntry } from "../engine/story.js";

const K = WrappedSlideKind;
const story: WrappedStory = { year: 2026, days: [], dots: [], slides: [] };

type SlideProps = { entry: SlideEntry<WrappedSlide>; story: WrappedStory };

const night = PAYLOADS[K.BusyNight]!.busyNight!;

const show = (chapter: Component<SlideProps>, payload: Partial<WrappedSlide>) =>
  render(chapter, {
    props: {
      entry: {
        type: "slide",
        chapter: "Numbers",
        seconds: 7,
        slide: { seconds: 7, ...payload } as WrappedSlide,
      },
      story,
    },
  });

const SLIDES: [string, Component<SlideProps>, Partial<WrappedSlide>, RegExp[]][] = [
  [
    "a meal",
    Numbers,
    { kind: K.Decisions, decisions: { doses: 900, meals: 1 } },
    [/^\s*meal you counted\s*$/],
  ],
  [
    "a loop change and a rise",
    Numbers,
    { kind: K.Loop, loop: { changes: 1, unannounced: 1 } },
    [/^\s*change your loop made,/, /took care of\s+1 rise with no carbs/],
  ],
  [
    "a compression low",
    Nights,
    { kind: K.Compression, compression: { count: 1 } },
    [/^\s*time your sensor probably read low/],
  ],
  [
    "a change overnight",
    Nights,
    { kind: K.BusyNight, busyNight: { ...night, changes: night.changes!.slice(0, 1) } },
    [/^\s*1 change to your insulin\s*$/, /It changed course\s+1 time overnight/],
  ],
  [
    "a dose of one unit",
    Odd,
    { kind: K.SignatureBolus, signatureBolus: { units: 1, times: 70, sizes: [1], total: 70 } },
    [/Your signature dose was\s+1 unit\s*\./],
  ],
];

describe("a slide with a count of 1", () => {
  it.each(SLIDES)("words %s in the singular", async (_, chapter, payload, texts) => {
    await show(chapter, payload);
    for (const text of texts) await expect.element(page.getByText(text)).toBeInTheDocument();
  });
});
