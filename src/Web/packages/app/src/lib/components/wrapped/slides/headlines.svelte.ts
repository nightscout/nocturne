// The coda card's facts: the slide kinds the API ranks as the story's headlines, each named and
// given its figure from the story's slide of that kind.
import { wholePercent, fixedPercent } from "#lib/utils/formatting.js";
import {
  WrappedGrowthFigure,
  WrappedSlideKind,
  type WrappedCrewPayload,
  type WrappedSlide,
  type WrappedStory,
} from "@nocturne/api-client";
import { growthFigureName, minutesText } from "./names.svelte.js";
import {
  clockText,
  compactText,
  decimalText,
  dayMonthText,
  glucoseText,
  hourText,
  monthText,
  numberText,
  parseIsoDate,
  shownText,
  storyView,
  towerText,
  weekdayText,
} from "./story-format.js";

export interface Headline {
  kind: WrappedSlideKind;
  label: string;
  value: string;
}

function headline(slide: WrappedSlide, story: WrappedStory): Omit<Headline, "kind"> | null {
  const view = storyView(story);
  const unit = view.unitLabel;
  switch (slide.kind) {
    case WrappedSlideKind.Kit:
      return { label: "Sensors", value: numberText(slide.kit?.sensors ?? 0) };
    case WrappedSlideKind.Decisions:
      return { label: "Doses you gave", value: numberText(slide.decisions?.doses ?? 0) };
    case WrappedSlideKind.Loop:
      return { label: "Loop changes", value: numberText(slide.loop?.changes ?? 0) };
    case WrappedSlideKind.SharedWork:
      // @wc-include
      return {
        label: "Loop insulin at night",
        value: wholePercent(slide.sharedWork?.nightLoopPercent ?? 0),
      };
    case WrappedSlideKind.BestDay:
      return { label: "Best day", value: dayMonthText(parseIsoDate(slide.bestDay?.date)) };
    case WrappedSlideKind.LongestRun:
      // @wc-include
      return {
        label: "Longest run in range",
        value: `${numberText(slide.longestRun?.hours ?? 0)} h`,
      };
    case WrappedSlideKind.FullDays:
      return { label: "Full days in range", value: numberText(slide.fullDays?.count ?? 0) };
    case WrappedSlideKind.BestMonth:
      return { label: "Best month", value: monthText(slide.bestMonth?.month ?? 1) };
    case WrappedSlideKind.GoldenHour:
      return { label: "Golden hour", value: hourText(slide.goldenHour?.hour ?? 0, view.hour12) };
    case WrappedSlideKind.Weekday:
      return { label: "Your day", value: weekdayText(slide.weekday?.weekday ?? 1) };
    case WrappedSlideKind.TypicalDay:
      return {
        label: "Most typical day",
        value: dayMonthText(parseIsoDate(slide.typicalDay?.date)),
      };
    case WrappedSlideKind.SteadyMeals:
      return { label: "Steady meals", value: numberText(slide.steadyMeals?.count ?? 0) };
    case WrappedSlideKind.PreBolus:
      return { label: "Meals with a pre-bolus", value: numberText(slide.preBolus?.count ?? 0) };
    case WrappedSlideKind.Walks:
      return { label: "Walks after meals", value: numberText(slide.walks?.count ?? 0) };
    case WrappedSlideKind.Favourite:
      return {
        label: "Favorite number",
        value: `${shownText(slide.favourite?.value ?? 0, view.unit)} ${unit}`,
      };
    case WrappedSlideKind.NeverSeen:
      return {
        label: "The number you never saw",
        value: `${shownText(slide.neverSeen?.value ?? 0, view.unit)} ${unit}`,
      };
    case WrappedSlideKind.RepeatedDigits:
      return { label: "Repeated digits", value: numberText(slide.repeatedDigits?.times ?? 0) };
    case WrappedSlideKind.DateMatch:
      return { label: "Date matches", value: numberText(slide.dateMatch?.count ?? 0) };
    case WrappedSlideKind.ClockMatch:
      return { label: "Clock matches", value: numberText(slide.clockMatch?.count ?? 0) };
    case WrappedSlideKind.NoonMidnight:
      return { label: "Noon matched midnight", value: numberText(slide.noonMidnight?.count ?? 0) };
    case WrappedSlideKind.FiveInARow:
      return { label: "Five in a row", value: numberText(slide.fiveInARow?.count ?? 0) };
    case WrappedSlideKind.Milestone:
      return { label: "Milestone reading", value: numberText(slide.milestone?.nth ?? 0) };
    case WrappedSlideKind.FlattestHour:
      return {
        label: "Flattest hour",
        value: clockText(slide.flattestHour?.startMinute ?? 0, view.hour12),
      };
    case WrappedSlideKind.CarbNumber:
      // @wc-include
      return {
        label: "Favorite carb number",
        value: `${numberText(slide.carbNumber?.grams ?? 0)} g`,
      };
    case WrappedSlideKind.SignatureBolus:
      // @wc-include
      return {
        label: "Signature dose",
        value: `${decimalText(slide.signatureBolus?.units ?? 0, 2)} U`,
      };
    case WrappedSlideKind.Teacup:
      // @wc-include
      return { label: "Insulin", value: `${numberText(slide.teacup?.millilitres ?? 0, 1)} mL` };
    case WrappedSlideKind.Tower:
      // @wc-include
      return { label: "Readings, stacked", value: `${towerText(slide.tower?.metres ?? 0)} m` };
    case WrappedSlideKind.Steps:
      return { label: "Steps", value: compactText(slide.steps?.total ?? 0) };
    case WrappedSlideKind.TimeZones:
      return { label: "Time zones", value: numberText(slide.timeZones?.count ?? 0) };
    case WrappedSlideKind.Heartbeats:
      return { label: "Heartbeats", value: compactText(slide.heartbeats?.total ?? 0) };
    case WrappedSlideKind.Compression:
      return { label: "Compression lows", value: numberText(slide.compression?.count ?? 0) };
    case WrappedSlideKind.BestNight:
      return { label: "Best night", value: dayMonthText(parseIsoDate(slide.bestNight?.date)) };
    case WrappedSlideKind.SleptSteady:
      return { label: "Calmest hour", value: hourText(slide.sleptSteady?.hour ?? 0, view.hour12) };
    case WrappedSlideKind.BusyNight:
      return {
        label: "Busiest loop night",
        value: numberText(slide.busyNight?.changes?.length ?? 0),
      };
    case WrappedSlideKind.Growth: {
      const growth = slide.growth;
      const digits = growth?.figure === WrappedGrowthFigure.Gmi ? 1 : 0;
      return {
        label: growthFigureName(growth?.figure, view.unit),
        // @wc-include
        value: `${fixedPercent(growth?.from ?? 0, digits)} to ${fixedPercent(growth?.to ?? 0, digits)}`,
      };
    }
    case WrappedSlideKind.ComingBack:
      return {
        label: `Back above ${glucoseText(70, view.unit)} ${unit}`,
        value: minutesText(slide.comingBack?.medianMinutes ?? 0),
      };
    case WrappedSlideKind.Crew:
      return { label: "Your crew", value: numberText(crewCount(slide.crew)) };
    case WrappedSlideKind.Lineup:
      return { label: "Your setup", value: slide.lineup?.devices?.[0]?.name ?? "" };
    default:
      return null;
  }
}

/**
 * Everyone who followed along: the API's total, which counts past the names it sends, and never
 * fewer than those names.
 */
export function crewCount(crew: WrappedCrewPayload | undefined): number {
  return Math.max(crew?.total ?? 0, crew?.people?.length ?? 0);
}

/** The coda's headline facts, in the order the API ranked them. */
export function headlines(kinds: readonly WrappedSlideKind[], story: WrappedStory): Headline[] {
  const out: Headline[] = [];
  for (const kind of kinds) {
    const slide = story.slides?.find((s) => s.kind === kind);
    const fact = slide ? headline(slide, story) : null;
    if (fact && fact.value) out.push({ kind, ...fact });
  }
  return out;
}
