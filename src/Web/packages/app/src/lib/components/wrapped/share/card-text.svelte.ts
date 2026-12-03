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
import { formatList } from "#lib/utils/formatting.js";
import { crewSize, headlines } from "../slides/headlines.svelte.js";
import { archetypeLine, archetypeName, deviceKindLabel, growthFigureName } from "../slides/names.svelte.js";
import {
  clockText,
  compactText,
  decimalText,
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

const text = (lead: string, marks: string[] = [], figures: CardFigure[] = [], figureFirst = false): CardText => ({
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

/** A lead that opens with its figure, as the slide sets it: the value above, the rest under it. */
function opensWith(value: string, sentence: string): CardText {
  return sentence.startsWith(value) ? text(sentence.slice(value.length).trim(), [], [{ value }], true) : text(sentence, [value]);
}

/** The card's words for one slide; null for a slide with no payload. */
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
      return text("Your sensor kept count all year.", [], [opening(count, `${count} glucose readings`)]);
    }
    case WrappedSlideKind.Kit: {
      if (!slide.kit) return null;
      const sensors = `${numberText(slide.kit.sensors ?? 0)} sensors`;
      const sites = `${numberText(slide.kit.sites ?? 0)} sites`;
      return text(`You changed ${sensors} and ${sites}.`, [sensors, sites]);
    }
    case WrappedSlideKind.Decisions: {
      if (!slide.decisions) return null;
      const doses = numberText(slide.decisions.doses ?? 0);
      const meals = numberText(slide.decisions.meals ?? 0);
      return text("You made a lot of choices this year.", [], [
        opening(doses, `${doses} insulin doses you gave`),
        opening(meals, `${meals} meals you counted`),
      ]);
    }
    case WrappedSlideKind.Loop: {
      if (!slide.loop) return null;
      const changes = numberText(slide.loop.changes ?? 0);
      return opensWith(changes, `${changes} changes your loop made, so you did not have to.`);
    }
    case WrappedSlideKind.SharedWork: {
      if (!slide.sharedWork) return null;
      const night = numberText(slide.sharedWork.nightLoopPercent ?? 0);
      const day = numberText(slide.sharedWork.dayYouPercent ?? 0);
      return text("You and your loop shared the work.", ["shared the work"], [
        opening(`${night}%`, `${night}% of the insulin at night came from your loop`),
        opening(`${day}%`, `${day}% of the insulin in the day came from you`),
      ]);
    }

    case WrappedSlideKind.BestDay: {
      if (!slide.bestDay) return null;
      const date = weekdayDateText(parseIsoDate(slide.bestDay.date));
      const tir = numberText(slide.bestDay.tirPercent ?? 0);
      const low = glucoseText(view.range.low, view.unit);
      const high = glucoseText(view.range.high, view.unit);
      return text(`Your best day was ${date}.`, [date], [
        opening(`${tir}%`, `${tir}% in range, ${low} to ${high} ${unit}, from midnight to midnight`),
      ]);
    }
    case WrappedSlideKind.LongestRun: {
      if (!slide.longestRun) return null;
      const hours = numberText(slide.longestRun.hours ?? 0);
      return opensWith(hours, `${hours} hours in range with no break. Your longest run.`);
    }
    case WrappedSlideKind.FullDays: {
      if (!slide.fullDays) return null;
      const days = plural(slide.fullDays.count ?? 0, ["# day", "# days"]);
      return text(`${days} stayed in range from start to end.`, [days]);
    }
    case WrappedSlideKind.BestMonth: {
      if (!slide.bestMonth) return null;
      const month = monthText(slide.bestMonth.month ?? 1);
      const tir = numberText(slide.bestMonth.tirPercent ?? 0);
      return text(`${month} was your best month.`, [month], [opening(`${tir}%`, `${tir}% of the time in range`)]);
    }

    case WrappedSlideKind.GoldenHour: {
      if (!slide.goldenHour) return null;
      const hour = slide.goldenHour.hour ?? 0;
      const span = `${hourText(hour, view.hour12)} to ${hourText(hour + 1, view.hour12)}`;
      return text(`Your golden hour is ${span}.`, [span]);
    }
    case WrappedSlideKind.Weekday: {
      if (!slide.weekday) return null;
      const day = weekdayText(slide.weekday.weekday ?? 1);
      return text(`${day} is your day.`, [day]);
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
      return opensWith(count, `${count} meals stayed steady.`);
    }
    case WrappedSlideKind.PreBolus: {
      if (!slide.preBolus) return null;
      const meals = `${numberText(slide.preBolus.count ?? 0)} meals`;
      return text(`You gave a pre-bolus for ${meals}.`, [meals]);
    }
    case WrappedSlideKind.Walks: {
      if (!slide.walks) return null;
      const meals = `${numberText(slide.walks.count ?? 0)} meals`;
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
      const { label } = opening(`${value} ${unit}`, `${value} ${unit} never came up`);
      return text("In range, your glucose hit every number but one.", ["but one"], [{ value, unit, label }]);
    }
    case WrappedSlideKind.RepeatedDigits: {
      if (!slide.repeatedDigits) return null;
      const times = `${numberText(slide.repeatedDigits.times ?? 0)} times`;
      if (isMgdl(view.unit)) return text(`Your glucose read the same both ways ${times}.`, [times]);
      const values = formatList((slide.repeatedDigits.values ?? []).map((v) => shownText(v, view.unit)));
      return text(`${values} came up ${times}.`, [values]);
    }
    case WrappedSlideKind.DateMatch: {
      if (!slide.dateMatch) return null;
      const times = `${numberText(slide.dateMatch.count ?? 0)} times`;
      return text(`Your glucose hit the date ${times}.`, [times]);
    }
    case WrappedSlideKind.ClockMatch: {
      if (!slide.clockMatch) return null;
      const times = `${numberText(slide.clockMatch.count ?? 0)} times`;
      return text(`Your glucose matched the clock ${times}.`, [times]);
    }
    case WrappedSlideKind.NoonMidnight: {
      if (!slide.noonMidnight) return null;
      const days = `${numberText(slide.noonMidnight.count ?? 0)} days`;
      return text(`On ${days}, noon matched midnight.`, [days]);
    }
    case WrappedSlideKind.FiveInARow: {
      if (!slide.fiveInARow) return null;
      const times = `${numberText(slide.fiveInARow.count ?? 0)} times`;
      return text(`Five readings in a row, all the same. ${times}.`, [times]);
    }
    case WrappedSlideKind.Milestone: {
      if (!slide.milestone) return null;
      const at = parseLocalDateTime(slide.milestone.at);
      const time = clockText(minuteOfDay(at), view.hour12);
      return text(`Reading number ${numberText(slide.milestone.nth ?? 0)} came at ${time} on ${weekdayDateText(at)}.`, [time]);
    }
    case WrappedSlideKind.FlattestHour: {
      if (!slide.flattestHour) return null;
      const start = slide.flattestHour.startMinute ?? 0;
      const span = `${clockText(start, view.hour12)} to ${clockText((start + 60) % 1440, view.hour12)}`;
      return text(`Your flattest hour: ${span} on ${weekdayDateText(parseIsoDate(slide.flattestHour.date))}.`, [span]);
    }
    case WrappedSlideKind.CarbNumber: {
      if (!slide.carbNumber) return null;
      const grams = `${numberText(slide.carbNumber.grams ?? 0)} g`;
      return text(`Your favorite carb number was ${grams}.`, [grams]);
    }
    case WrappedSlideKind.SignatureBolus: {
      if (!slide.signatureBolus) return null;
      const units = `${decimalText(slide.signatureBolus.units ?? 0, 2)} units`;
      return text(`Your signature dose was ${units}.`, [units]);
    }
    case WrappedSlideKind.Teacup: {
      if (!slide.teacup) return null;
      const volume = `${numberText(slide.teacup.millilitres ?? 0, 1)} mL`;
      return text(`All year, your insulin would fill ${volume}.`, [volume]);
    }
    case WrappedSlideKind.Tower: {
      if (!slide.tower) return null;
      const metres = slide.tower.metres ?? 0;
      const height = `${towerText(metres)} m`;
      return text(`Stacked 1 mm each, your readings would stand ${height} tall.`, [height]);
    }
    case WrappedSlideKind.Steps: {
      if (!slide.steps) return null;
      const steps = `${compactText(slide.steps.total ?? 0)} steps`;
      return text(`You walked ${steps} this year.`, [steps]);
    }
    case WrappedSlideKind.TimeZones: {
      if (!slide.timeZones) return null;
      const zones = `${numberText(slide.timeZones.count ?? slide.timeZones.zones?.length ?? 0)} time zones`;
      return text(`Your glucose went to ${zones} with you.`, [zones]);
    }
    case WrappedSlideKind.Heartbeats: {
      if (!slide.heartbeats) return null;
      const beats = `${compactText(slide.heartbeats.total ?? 0)} heartbeats`;
      return text(`Your watch counted about ${beats} this year.`, [beats]);
    }

    case WrappedSlideKind.Compression: {
      if (!slide.compression) return null;
      const count = numberText(slide.compression.count ?? 0);
      return opensWith(count, `${count} times your sensor probably read low from pressure at night.`);
    }
    case WrappedSlideKind.BestNight: {
      if (!slide.bestNight) return null;
      const date = weekdayDateText(parseIsoDate(slide.bestNight.date));
      return text(`Your best night was ${date}.`, [date]);
    }
    case WrappedSlideKind.SleptSteady: {
      if (!slide.sleptSteady) return null;
      return text("Your steadiest hour of the year was one you slept through.", ["slept through"]);
    }
    case WrappedSlideKind.BusyNight: {
      if (!slide.busyNight) return null;
      const date = weekdayDateText(parseIsoDate(slide.busyNight.date));
      return text(`On ${date}, your loop worked all night.`, [date]);
    }

    case WrappedSlideKind.Growth: {
      if (!slide.growth) return null;
      const digits = slide.growth.figure === WrappedGrowthFigure.Gmi ? 1 : 0;
      const from = `${numberText(slide.growth.from ?? 0, digits)}%`;
      const to = `${numberText(slide.growth.to ?? 0, digits)}%`;
      return text(`${growthFigureName(slide.growth.figure, view.unit)} went from ${from} to ${to}.`, [from, to]);
    }
    case WrappedSlideKind.ComingBack: {
      if (!slide.comingBack) return null;
      const lows = numberText(slide.comingBack.lows ?? 0);
      const minutes = numberText(slide.comingBack.medianMinutes ?? 0);
      return text(`Lows happen. You came back from ${lows} of them.`, [lows], [
        opening(minutes, `${minutes} minutes, typically, from the start of a low to its end`),
      ]);
    }

    case WrappedSlideKind.Crew: {
      if (!slide.crew) return null;
      const people = plural(crewSize(slide.crew), ["# person", "# people"]);
      return text(`${people} followed along this year.`, [people]);
    }
    case WrappedSlideKind.Lineup: {
      if (!slide.lineup) return null;
      const headliner = slide.lineup.devices?.[0];
      return text(
        `Your setup, ${view.year}`,
        [],
        headliner?.name ? [{ value: headliner.name, label: deviceKindLabel(headliner.kind) }] : [],
      );
    }

    default:
      return null;
  }
}

/**
 * The coda's card: the archetype, the reading count and the story's headline facts. The year's
 * time in range stays off it: no headline is about it.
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
export function cardFileName(year: number, kind: string): string {
  return `nocturne-${year}-${kind}.png`;
}

/** The words that name a card for the share sheet. */
export function cardTitle(year: number): string {
  return `Your ${year} in review`;
}

/** The card's top line, as the story's. */
export function yourYear(year: number): string {
  return `Your ${year}`;
}
