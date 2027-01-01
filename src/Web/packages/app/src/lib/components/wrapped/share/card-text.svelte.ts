// The words on a share card: each slide's lead and key figure, as the slide writes them, and the
// coda's summary. A card carries a clinical number only when the slide is about it, never a name
// of another person, and nothing the slide does not show.
import {
  WrappedGrowthFigure,
  WrappedSlideKind,
  type WrappedCodaPayload,
  type WrappedSlide,
  type WrappedStory,
} from "@nocturne/api-client";
import { plural } from "#lib/utils/plural.js";
import { formatList, wholePercent, fixedPercent } from "#lib/utils/formatting.js";
import { crewCount, headlines } from "../slides/headlines.svelte.js";
import {
  archetypeLine,
  archetypeName,
  deviceKindLabel,
  growthFigureName,
} from "../slides/names.svelte.js";
import {
  clockText,
  compactText,
  glucoseText,
  hourText,
  isMgdl,
  minuteOfDay,
  monthText,
  numberText,
  parseIsoDate,
  parseLocalDateTime,
  shownText,
  storyView,
  towerText,
  weekdayDateText,
  weekdayText,
} from "../slides/story-format.js";

/** A figure set large: the value, its unit beside it, and a line under it. */
export interface CardFigure {
  value: string;
  unit?: string;
  /** A line over the value. */
  over?: string;
  label?: string;
}

export interface CardText {
  lead: string;
  /** Parts of the lead set in the chapter accent, as the slide's emphasis. */
  marks: string[];
  figures: CardFigure[];
  /** The figure stands above the lead, as on the slide. */
  figureFirst: boolean;
}

export interface CardFact {
  label: string;
  value: string;
}

export interface CardSummary {
  you: string;
  archetype?: string;
  facts: CardFact[];
}

const text = (
  lead: string,
  marks: string[] = [],
  figures: CardFigure[] = [],
  figureFirst = false
): CardText => ({
  lead,
  marks,
  figures,
  figureFirst,
});

/**
 * A figure written as one sentence that opens with its value ("98,765 glucose readings"), so the
 * sentence translates whole: the value stands large and the rest of the sentence goes under it.
 * Where a translation moves the value, the whole sentence goes under it.
 */
function opening(value: string, sentence: string): CardFigure {
  const rest = sentence.startsWith(value) ? sentence.slice(value.length).trim() : sentence;
  return { value, label: rest };
}

/**
 * A lead whose emphasis is written into it between asterisks, so a translation keeps the accent on
 * its own words for that phrase.
 */
function marked(lead: string, figures: CardFigure[] = []): CardText {
  const marks = [...lead.matchAll(/\*([^*]+)\*/g)].map((m) => m[1] ?? "").filter(Boolean);
  return text(lead.replaceAll("*", ""), marks, figures);
}

/** A lead that opens with its figure, as the slide sets it: the value above, the rest under it. */
function opensWith(value: string, sentence: string): CardText {
  return sentence.startsWith(value)
    ? text(sentence.slice(value.length).trim(), [], [{ value }], true)
    : text(sentence, [value]);
}

/**
 * The card's words for one slide; null for a slide with no card.
 *
 * wuchale skips a script string that opens with a placeholder or a lowercase word, so each such
 * string stands in its own statement under `@wc-include`. An emphasised phrase is either a
 * placeholder of its lead, so the mark is the translated value the lead holds, or a span marked in
 * the lead (see {@link marked}); never a separate literal, which a translated lead would not hold.
 */
export function cardText(slide: WrappedSlide, story: WrappedStory): CardText | null {
  const view = storyView(story);
  const unit = view.unitLabel;
  switch (slide.kind) {
    case WrappedSlideKind.Cover:
      // The year is the cover's chart: its dots spell it.
      return text("One night, from dusk to dawn.");

    case WrappedSlideKind.Readings: {
      if (!slide.readings) return null;
      const count = numberText(slide.readings.count ?? 0);
      // @wc-include
      const label = `${count} glucose readings`;
      return text("Your sensor kept count all year.", [], [opening(count, label)]);
    }
    case WrappedSlideKind.Kit: {
      if (!slide.kit) return null;
      const siteCount = slide.kit.sites ?? 0;
      // @wc-include
      const sensors = plural(slide.kit.sensors ?? 0, ["# sensor", "# sensors"]);
      // A person on pens changes sensors and no sites, so the sites go unsaid, as on the slide.
      if (siteCount <= 0) return text(`You changed ${sensors}.`, [sensors]);
      // @wc-include
      const sites = plural(siteCount, ["# site", "# sites"]);
      return text(`You changed ${sensors} and ${sites}.`, [sensors, sites]);
    }
    case WrappedSlideKind.Decisions: {
      if (!slide.decisions) return null;
      const doses = numberText(slide.decisions.doses ?? 0);
      const meals = numberText(slide.decisions.meals ?? 0);
      // @wc-include
      const dosesLabel = `${doses} insulin doses you gave`;
      const mealsLabel = plural(slide.decisions.meals ?? 0, [
        "# meal you counted",
        "# meals you counted",
      ]);
      return text(
        "You made a lot of choices this year.",
        [],
        [opening(doses, dosesLabel), opening(meals, mealsLabel)]
      );
    }
    case WrappedSlideKind.Loop: {
      if (!slide.loop) return null;
      const changes = numberText(slide.loop.changes ?? 0);
      const sentence = plural(slide.loop.changes ?? 0, [
        "# change your loop made, so you did not have to.",
        "# changes your loop made, so you did not have to.",
      ]);
      return opensWith(changes, sentence);
    }
    case WrappedSlideKind.SharedWork: {
      if (!slide.sharedWork) return null;
      const night = wholePercent(slide.sharedWork.nightLoopPercent ?? 0);
      const day = wholePercent(slide.sharedWork.dayYouPercent ?? 0);
      // @wc-include
      const nightLabel = `${night} of the insulin at night came from your loop`;
      // @wc-include
      const dayLabel = `${day} of the insulin in the day came from you`;
      return marked("You and your loop *shared the work*.", [
        opening(night, nightLabel),
        opening(day, dayLabel),
      ]);
    }

    case WrappedSlideKind.BestDay: {
      if (!slide.bestDay) return null;
      const date = weekdayDateText(parseIsoDate(slide.bestDay.date));
      const tir = wholePercent(slide.bestDay.tirPercent ?? 0);
      const low = glucoseText(view.range.low, view.unit);
      const high = glucoseText(view.range.high, view.unit);
      // @wc-include
      const label = `${tir} in range, ${low} to ${high} ${unit}, from midnight to midnight`;
      return text(`Your best day was ${date}.`, [date], [opening(tir, label)]);
    }
    case WrappedSlideKind.LongestRun: {
      if (!slide.longestRun) return null;
      const hours = numberText(slide.longestRun.hours ?? 0);
      // @wc-include
      const sentence = `${hours} hours in range with no break. Your longest run.`;
      return opensWith(hours, sentence);
    }
    case WrappedSlideKind.FullDays: {
      if (!slide.fullDays) return null;
      // @wc-include
      const days = plural(slide.fullDays.count ?? 0, ["# day", "# days"]);
      // @wc-include
      const lead = `${days} stayed in range from start to end.`;
      return text(lead, [days]);
    }
    case WrappedSlideKind.BestMonth: {
      if (!slide.bestMonth) return null;
      const month = monthText(slide.bestMonth.month ?? 1);
      const tir = wholePercent(slide.bestMonth.tirPercent ?? 0);
      // @wc-include
      const lead = `${month} was your best month.`;
      // @wc-include
      const label = `${tir} of the time in range`;
      return text(lead, [month], [opening(tir, label)]);
    }

    case WrappedSlideKind.GoldenHour: {
      if (!slide.goldenHour) return null;
      const hour = slide.goldenHour.hour ?? 0;
      const from = hourText(hour, view.hour12);
      const to = hourText(hour + 1, view.hour12);
      // @wc-include
      const span = `${from} to ${to}`;
      return text(`Your golden hour is ${span}.`, [span]);
    }
    case WrappedSlideKind.Weekday: {
      if (!slide.weekday) return null;
      const day = weekdayText(slide.weekday.weekday ?? 1);
      // @wc-include
      const lead = `${day} is your day.`;
      return text(lead, [day]);
    }
    case WrappedSlideKind.TypicalDay: {
      if (!slide.typicalDay) return null;
      const date = weekdayDateText(parseIsoDate(slide.typicalDay.date));
      return text(`Your most typical day was ${date}.`, [date]);
    }
    case WrappedSlideKind.Archetype: {
      if (!slide.archetype || !archetypeName(slide.archetype.archetype)) return null;
      const id = slide.archetype.archetype;
      return text(archetypeLine(id), [], [{ value: archetypeName(id), over: "You are" }], true);
    }

    case WrappedSlideKind.SteadyMeals: {
      if (!slide.steadyMeals) return null;
      const count = numberText(slide.steadyMeals.count ?? 0);
      // @wc-include
      const sentence = `${count} meals stayed steady.`;
      return opensWith(count, sentence);
    }
    case WrappedSlideKind.PreBolus: {
      if (!slide.preBolus) return null;
      const count = numberText(slide.preBolus.count ?? 0);
      // @wc-include
      const meals = `${count} meals`;
      return text(`You gave a pre-bolus for ${meals}.`, [meals]);
    }
    case WrappedSlideKind.Walks: {
      if (!slide.walks) return null;
      const count = numberText(slide.walks.count ?? 0);
      // @wc-include
      const meals = `${count} meals`;
      return text(`You went for a walk after ${meals}.`, [meals]);
    }

    case WrappedSlideKind.Favourite: {
      if (!slide.favourite) return null;
      const value = `${shownText(slide.favourite.value ?? 0, view.unit)} ${unit}`;
      return text(`Your glucose's favorite number was ${value}.`, [value]);
    }
    case WrappedSlideKind.NeverSeen: {
      if (!slide.neverSeen) return null;
      const value = shownText(slide.neverSeen.value ?? 0, view.unit);
      const shown = `${value} ${unit}`;
      // @wc-include
      const sentence = `${shown} never came up`;
      const { label } = opening(shown, sentence);
      return marked("In range, your glucose hit every number *but one*.", [{ value, unit, label }]);
    }
    case WrappedSlideKind.RepeatedDigits: {
      if (!slide.repeatedDigits) return null;
      const count = numberText(slide.repeatedDigits.times ?? 0);
      // @wc-include
      const times = `${count} times`;
      if (isMgdl(view.unit)) return text(`Your glucose read the same both ways ${times}.`, [times]);
      const values = formatList(
        (slide.repeatedDigits.values ?? []).map((v) => shownText(v, view.unit))
      );
      // @wc-include
      const lead = `${values} ${unit} came up ${times}.`;
      return text(lead, [values]);
    }
    case WrappedSlideKind.DateMatch: {
      if (!slide.dateMatch) return null;
      const count = numberText(slide.dateMatch.count ?? 0);
      // @wc-include
      const times = `${count} times`;
      return text(`Your glucose hit the date ${times}.`, [times]);
    }
    case WrappedSlideKind.ClockMatch: {
      if (!slide.clockMatch) return null;
      const count = numberText(slide.clockMatch.count ?? 0);
      // @wc-include
      const times = `${count} times`;
      return text(`Your glucose matched the clock ${times}.`, [times]);
    }
    case WrappedSlideKind.NoonMidnight: {
      if (!slide.noonMidnight) return null;
      const count = numberText(slide.noonMidnight.count ?? 0);
      // @wc-include
      const days = `${count} days`;
      return text(`On ${days}, noon matched midnight.`, [days]);
    }
    case WrappedSlideKind.FiveInARow: {
      if (!slide.fiveInARow) return null;
      const count = numberText(slide.fiveInARow.count ?? 0);
      // @wc-include
      const times = `${count} times`;
      return text(`Five readings in a row, all the same. ${times}.`, [times]);
    }
    case WrappedSlideKind.Milestone: {
      if (!slide.milestone) return null;
      const at = parseLocalDateTime(slide.milestone.at);
      const time = clockText(minuteOfDay(at), view.hour12);
      return text(
        `Reading number ${numberText(slide.milestone.nth ?? 0)} came at ${time} on ${weekdayDateText(at)}.`,
        [time]
      );
    }
    case WrappedSlideKind.FlattestHour: {
      if (!slide.flattestHour) return null;
      const start = slide.flattestHour.startMinute ?? 0;
      const from = clockText(start, view.hour12);
      const to = clockText((start + 60) % 1440, view.hour12);
      const date = weekdayDateText(parseIsoDate(slide.flattestHour.date));
      // @wc-include
      const span = `${from} to ${to}`;
      return text(`Your flattest hour: ${span} on ${date}.`, [span]);
    }
    case WrappedSlideKind.CarbNumber: {
      if (!slide.carbNumber) return null;
      const count = numberText(slide.carbNumber.grams ?? 0);
      // @wc-include
      const grams = `${count} g`;
      return text(`Your favorite carb number was ${grams}.`, [grams]);
    }
    case WrappedSlideKind.SignatureBolus: {
      if (!slide.signatureBolus) return null;
      const units = plural(slide.signatureBolus.units ?? 0, ["# unit", "# units"]);
      return text(`Your signature dose was ${units}.`, [units]);
    }
    case WrappedSlideKind.Teacup: {
      if (!slide.teacup) return null;
      const count = numberText(slide.teacup.millilitres ?? 0, 1);
      // @wc-include
      const volume = `${count} mL`;
      return text(`All year, your insulin would fill ${volume}.`, [volume]);
    }
    case WrappedSlideKind.Tower: {
      if (!slide.tower) return null;
      const metres = towerText(slide.tower.metres ?? 0);
      // @wc-include
      const height = `${metres} m`;
      return text(`Stacked 1 mm each, your readings would stand ${height} tall.`, [height]);
    }
    case WrappedSlideKind.Steps: {
      if (!slide.steps) return null;
      const count = compactText(slide.steps.total ?? 0);
      // @wc-include
      const steps = `${count} steps`;
      return text(`You walked ${steps} this year.`, [steps]);
    }
    case WrappedSlideKind.TimeZones: {
      if (!slide.timeZones) return null;
      const count = numberText(slide.timeZones.count ?? slide.timeZones.zones?.length ?? 0);
      // @wc-include
      const zones = `${count} time zones`;
      return text(`Your glucose went to ${zones} with you.`, [zones]);
    }
    case WrappedSlideKind.Heartbeats: {
      if (!slide.heartbeats) return null;
      const count = compactText(slide.heartbeats.total ?? 0);
      // @wc-include
      const beats = `${count} heartbeats`;
      return text(`Your watch counted about ${beats} this year.`, [beats]);
    }

    case WrappedSlideKind.Compression: {
      if (!slide.compression) return null;
      const count = numberText(slide.compression.count ?? 0);
      const sentence = plural(slide.compression.count ?? 0, [
        "# time your sensor probably read low from pressure at night.",
        "# times your sensor probably read low from pressure at night.",
      ]);
      return opensWith(count, sentence);
    }
    case WrappedSlideKind.BestNight: {
      if (!slide.bestNight) return null;
      const date = weekdayDateText(parseIsoDate(slide.bestNight.date));
      return text(`Your best night was ${date}.`, [date]);
    }
    case WrappedSlideKind.SleptSteady: {
      if (!slide.sleptSteady) return null;
      return marked("Your steadiest hour of the year was one you *slept through*.");
    }
    case WrappedSlideKind.BusyNight: {
      if (!slide.busyNight) return null;
      const date = weekdayDateText(parseIsoDate(slide.busyNight.date));
      return text(`On ${date}, your loop worked all night.`, [date]);
    }

    case WrappedSlideKind.Growth: {
      if (!slide.growth) return null;
      const digits = slide.growth.figure === WrappedGrowthFigure.Gmi ? 1 : 0;
      const name = growthFigureName(slide.growth.figure, view.unit);
      const from = fixedPercent(slide.growth.from ?? 0, digits);
      const to = fixedPercent(slide.growth.to ?? 0, digits);
      // @wc-include
      const lead = `${name} went from ${from} to ${to}.`;
      return text(lead, [from, to]);
    }
    case WrappedSlideKind.ComingBack: {
      if (!slide.comingBack) return null;
      const lows = numberText(slide.comingBack.lows ?? 0);
      const minutes = numberText(slide.comingBack.medianMinutes ?? 0);
      // @wc-include
      const label = `${minutes} minutes, typically, from the start of a low to its end`;
      return text(
        `Lows happen. You came back from ${lows} of them.`,
        [lows],
        [opening(minutes, label)]
      );
    }

    case WrappedSlideKind.Crew: {
      if (!slide.crew) return null;
      // @wc-include
      const people = plural(crewCount(slide.crew), ["# person", "# people"]);
      // @wc-include
      const lead = `${people} followed along this year.`;
      return text(lead, [people]);
    }
    case WrappedSlideKind.Lineup: {
      if (!slide.lineup) return null;
      const headliner = slide.lineup.devices?.[0];
      return text(
        `Your setup, ${view.year}`,
        [],
        headliner?.name ? [{ value: headliner.name, label: deviceKindLabel(headliner.kind) }] : []
      );
    }

    default:
      return null;
  }
}

/**
 * The coda's card: the archetype, the reading count and the story's headline facts. The year's time
 * in range stays off it: no headline is about it.
 */
export function summaryText(coda: WrappedCodaPayload, story: WrappedStory): CardSummary {
  return {
    you: "You are",
    archetype: archetypeName(coda.archetype) || undefined,
    facts: [
      { label: "Readings", value: numberText(coda.readings ?? 0) },
      ...headlines(coda.headlines ?? [], story).map(({ label, value }) => ({ label, value })),
    ],
  };
}

/** The image's file name. */
export function cardFileName(year: number, kind: string, size: string): string {
  return `nocturne-${year}-${kind}-${size}.png`;
}

/** The words that name a card for the share sheet. */
export function cardTitle(year: number): string {
  return `Your ${year} in review`;
}

/** The words a public link is posted with. They hold no figure and no name. */
export function shareText(year: number): string {
  return `My ${year} in review`;
}

/** The card's top line, as the story's. */
export function yourYear(year: number): string {
  return `Your ${year}`;
}
