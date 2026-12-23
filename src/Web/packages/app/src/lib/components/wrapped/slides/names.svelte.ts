// The words for the API's ids. Each function builds its strings per call, so wuchale reads them in
// the current locale.
import { onePlacePercent, typedPercent, wholePercent } from "#lib/utils/formatting.js";
import {
  WrappedArchetype,
  WrappedDeviceKind,
  WrappedGrowthFigure,
  WrappedLandmark,
  WrappedRoute,
  WrappedSlideKind,
  WrappedTraitId,
  type WrappedTrait,
  type WrappedUnit,
} from "@nocturne/api-client";
import type { VesselId } from "../formations/odd-formations.js";
import { glucoseText, hourText, numberText, unitLabel } from "./story-format.js";

/** Each slide's accessible name: what a screen reader hears as the story moves on. */
export function slideLabel(kind: WrappedSlideKind | undefined): string {
  const labels: Record<WrappedSlideKind, string> = {
    [WrappedSlideKind.Cover]: "Your year",
    [WrappedSlideKind.Readings]: "Your readings",
    [WrappedSlideKind.Kit]: "Your sensors and sites",
    [WrappedSlideKind.Decisions]: "Your doses and meals",
    [WrappedSlideKind.Loop]: "Your loop",
    [WrappedSlideKind.SharedWork]: "Who gave the insulin",
    [WrappedSlideKind.BestDay]: "Your best day",
    [WrappedSlideKind.LongestRun]: "Your longest time in range",
    [WrappedSlideKind.FullDays]: "Your full days in range",
    [WrappedSlideKind.BestMonth]: "Your best month",
    [WrappedSlideKind.GoldenHour]: "Your best hour",
    [WrappedSlideKind.Weekday]: "Your best weekday",
    [WrappedSlideKind.TypicalDay]: "Your most typical day",
    [WrappedSlideKind.Archetype]: "Your type",
    [WrappedSlideKind.SteadyMeals]: "Steady meals",
    [WrappedSlideKind.PreBolus]: "Insulin before meals",
    [WrappedSlideKind.Walks]: "Walks after meals",
    [WrappedSlideKind.Favourite]: "Your favorite number",
    [WrappedSlideKind.NeverSeen]: "The number you never saw",
    [WrappedSlideKind.RepeatedDigits]: "Repeated digits",
    [WrappedSlideKind.DateMatch]: "Glucose that matched the date",
    [WrappedSlideKind.ClockMatch]: "Glucose that matched the clock",
    [WrappedSlideKind.NoonMidnight]: "Noon and midnight",
    [WrappedSlideKind.FiveInARow]: "Five in a row",
    [WrappedSlideKind.Milestone]: "Your milestone reading",
    [WrappedSlideKind.FlattestHour]: "Your flattest hour",
    [WrappedSlideKind.CarbNumber]: "Your favorite carb number",
    [WrappedSlideKind.SignatureBolus]: "Your signature dose",
    [WrappedSlideKind.Teacup]: "Your insulin by volume",
    [WrappedSlideKind.Tower]: "Your readings, stacked",
    [WrappedSlideKind.Steps]: "Your steps",
    [WrappedSlideKind.TimeZones]: "Your time zones",
    [WrappedSlideKind.Heartbeats]: "Your heartbeats",
    [WrappedSlideKind.Compression]: "Compression lows",
    [WrappedSlideKind.BestNight]: "Your best night",
    [WrappedSlideKind.SleptSteady]: "Your calmest hour",
    [WrappedSlideKind.BusyNight]: "Your loop's busiest night",
    [WrappedSlideKind.Growth]: "How you grew",
    [WrappedSlideKind.ComingBack]: "Coming back from lows",
    [WrappedSlideKind.Crew]: "Your crew",
    [WrappedSlideKind.Lineup]: "Your devices",
    [WrappedSlideKind.Coda]: "Your card",
  };
  return kind ? labels[kind] : "";
}

export function archetypeName(id: WrappedArchetype | undefined): string {
  switch (id) {
    case WrappedArchetype.NightOwl:
      return "The Night Owl";
    case WrappedArchetype.EarlyBird:
      return "The Early Bird";
    case WrappedArchetype.WeekendRider:
      return "The Weekend Rider";
    case WrappedArchetype.SteadyHand:
      return "The Steady Hand";
    case WrappedArchetype.Planner:
      return "The Planner";
    case WrappedArchetype.Walker:
      return "The Walker";
    case WrappedArchetype.Climber:
      return "The Climber";
    default:
      return "";
  }
}

export function archetypeLine(id: WrappedArchetype | undefined): string {
  switch (id) {
    case WrappedArchetype.NightOwl:
      return "Your nights are your steadiest hours.";
    case WrappedArchetype.EarlyBird:
      return "Your mornings are your steadiest hours.";
    case WrappedArchetype.WeekendRider:
      return "Your weekends are your steadiest days.";
    case WrappedArchetype.SteadyHand:
      return "Your glucose stayed calm through the year.";
    case WrappedArchetype.Planner:
      return "You gave insulin before you ate, meal after meal.";
    case WrappedArchetype.Walker:
      return "You often went for a walk after you ate.";
    case WrappedArchetype.Climber:
      return "Your time in range went up through the year.";
    default:
      return "";
  }
}

/** One trait as a line of the archetype slide. */
export function traitText(trait: WrappedTrait, hour12: boolean): string {
  const value = trait.value ?? 0;
  const whole = numberText(value);
  switch (trait.id) {
    case WrappedTraitId.NightTir:
      // @wc-include
      return `${wholePercent(value)} in range from ${hourText(0, hour12)} to ${hourText(6, hour12)}`;
    case WrappedTraitId.QuietNights:
      // @wc-include
      return `${wholePercent(value)} of nights in range from start to end`;
    case WrappedTraitId.CalmestHour:
      return `Calmest hour: ${hourText(value, hour12)}`;
    case WrappedTraitId.MorningTir:
      // @wc-include
      return `${wholePercent(value)} in range from ${hourText(6, hour12)} to ${hourText(10, hour12)}`;
    case WrappedTraitId.WeekendTir:
      // @wc-include
      return `${wholePercent(value)} in range on weekends`;
    case WrappedTraitId.WeekdayTir:
      // @wc-include
      return `${wholePercent(value)} in range on weekdays`;
    case WrappedTraitId.Tir:
      // @wc-include
      return `${wholePercent(value)} in range over the year`;
    case WrappedTraitId.Cv:
      return `Glucose variability (CV): ${onePlacePercent(value)}`;
    case WrappedTraitId.Gmi:
      return `GMI: ${onePlacePercent(value)}`;
    case WrappedTraitId.PreBolusPercent:
      return `A pre-bolus for ${wholePercent(value)} of meals`;
    case WrappedTraitId.LeadMinutes:
      return `Insulin typically ${whole} minutes before a meal`;
    case WrappedTraitId.SteadyMealPercent:
      // @wc-include
      return `${wholePercent(value)} of the meals with enough readings stayed in range`;
    case WrappedTraitId.WalkPercent:
      return `A walk after ${wholePercent(value)} of meals`;
    case WrappedTraitId.TirFrom:
      // @wc-include
      return `${wholePercent(value)} in range in your first 90 days`;
    case WrappedTraitId.TirTo:
      // @wc-include
      return `${wholePercent(value)} in range in your last 90 days`;
    default:
      return whole;
  }
}

/** Minutes as a chart label; `orMore` for the open end of an axis. */
export function minutesText(minutes: number, orMore = false): string {
  const n = numberText(minutes);
  if (orMore) {
    // @wc-include
    return `${n}+ min`;
  }
  // @wc-include
  return `${n} min`;
}

/** A vessel, as the label at its brim. */
export function vesselName(id: VesselId): string {
  switch (id) {
    case "teaspoon":
      return "Teaspoon";
    case "tablespoon":
      return "Tablespoon";
    case "espressoCup":
      return "Espresso cup";
    case "teacup":
      return "Teacup";
    case "mug":
      return "Mug";
    case "teapot":
      return "Teapot";
    case "kettle":
      return "Kettle";
    case "bucket":
      return "Bucket";
  }
}

/**
 * How much of a vessel the insulin takes: `percent` of it, or more than it holds. Only the bucket,
 * the largest, can overflow (`vesselFor`).
 */
export function vesselLine(id: VesselId, percent: number, overflows: boolean): string {
  const part = typedPercent(percent);
  const full = percent >= 100;
  switch (id) {
    case "teaspoon":
      return full ? "That fills a teaspoon." : `That fills about ${part} of a teaspoon.`;
    case "tablespoon":
      return full ? "That fills a tablespoon." : `That fills about ${part} of a tablespoon.`;
    case "espressoCup":
      return full ? "That fills an espresso cup." : `That fills about ${part} of an espresso cup.`;
    case "teacup":
      return full ? "That fills a teacup." : `That fills about ${part} of a teacup.`;
    case "mug":
      return full ? "That fills a mug." : `That fills about ${part} of a mug.`;
    case "teapot":
      return full ? "That fills a teapot." : `That fills about ${part} of a teapot.`;
    case "kettle":
      return full ? "That fills a kettle." : `That fills about ${part} of a kettle.`;
    case "bucket":
      if (overflows) return "That is more than a bucket holds.";
      return full ? "That fills a bucket." : `That fills about ${part} of a bucket.`;
  }
}

export interface LandmarkWords {
  /** The landmark, as the label in the picture. */
  name: string;
  /** The sentence that compares the stack with it. */
  line: string;
}

/** The words for a landmark; undefined for one a newer API names, which gets no comparison. */
export function landmarkWords(id: WrappedLandmark | undefined): LandmarkWords | undefined {
  const words: Record<WrappedLandmark, LandmarkWords> = {
    [WrappedLandmark.BasketballHoop]: {
      name: "Basketball hoop",
      line: "That is taller than a basketball hoop.",
    },
    [WrappedLandmark.LondonBus]: { name: "London bus", line: "That is taller than a London bus." },
    [WrappedLandmark.Giraffe]: { name: "Giraffe", line: "That is taller than a giraffe." },
    [WrappedLandmark.ChristTheRedeemer]: {
      name: "Christ the Redeemer",
      line: "That is taller than Christ the Redeemer.",
    },
    [WrappedLandmark.NiagaraFalls]: {
      name: "Niagara Falls",
      line: "That is taller than Niagara Falls.",
    },
    [WrappedLandmark.LeaningTowerOfPisa]: {
      name: "Leaning Tower of Pisa",
      line: "That is taller than the Leaning Tower of Pisa.",
    },
    [WrappedLandmark.TajMahal]: { name: "Taj Mahal", line: "That is taller than the Taj Mahal." },
    [WrappedLandmark.StatueOfLiberty]: {
      name: "Statue of Liberty",
      line: "That is taller than the Statue of Liberty.",
    },
    [WrappedLandmark.BigBen]: { name: "Big Ben", line: "That is taller than Big Ben." },
    [WrappedLandmark.SydneyHarbourBridge]: {
      name: "Sydney Harbour Bridge",
      line: "That is taller than the Sydney Harbour Bridge.",
    },
    [WrappedLandmark.GreatPyramid]: {
      name: "Great Pyramid of Giza",
      line: "That is taller than the Great Pyramid of Giza.",
    },
    [WrappedLandmark.WashingtonMonument]: {
      name: "Washington Monument",
      line: "That is taller than the Washington Monument.",
    },
    [WrappedLandmark.EiffelTower]: {
      name: "Eiffel Tower",
      line: "That is taller than the Eiffel Tower.",
    },
    [WrappedLandmark.EmpireStateBuilding]: {
      name: "Empire State Building",
      line: "That is taller than the Empire State Building.",
    },
    [WrappedLandmark.BurjKhalifa]: {
      name: "Burj Khalifa",
      line: "That is taller than the Burj Khalifa.",
    },
  };
  return id ? words[id] : undefined;
}

export interface RouteWords {
  /** The sentence that compares the distance walked with the route. */
  line: string;
  /** The ends of the trail, when the route goes from one place to another. */
  from?: string;
  to?: string;
}

/**
 * The words for the distance walked and the route it passed. A route a newer API names gets the
 * distance alone.
 */
export function routeWords(
  id: WrappedRoute | undefined,
  kmWalked: number,
  kmOfRoute: number
): RouteWords {
  const km = numberText(kmWalked);
  const routeKm = numberText(kmOfRoute);
  const between = (from: string, to: string): RouteWords => ({
    line: `That is about ${km} km, more than the distance from ${from} to ${to} (${routeKm} km).`,
    from,
    to,
  });
  const words: Record<WrappedRoute, RouteWords> = {
    [WrappedRoute.Marathon]: {
      line: `That is about ${km} km, more than a marathon (${routeKm} km).`,
    },
    [WrappedRoute.SydneyToCanberra]: between("Sydney", "Canberra"),
    [WrappedRoute.SydneyToMelbourne]: between("Sydney", "Melbourne"),
    [WrappedRoute.SydneyToBrisbane]: between("Sydney", "Brisbane"),
    [WrappedRoute.SydneyToCairns]: between("Sydney", "Cairns"),
    [WrappedRoute.PerthToSydney]: between("Perth", "Sydney"),
    [WrappedRoute.AucklandToWellington]: between("Auckland", "Wellington"),
    [WrappedRoute.CapeReingaToBluff]: between("Cape Reinga", "Bluff"),
    [WrappedRoute.LondonToBrighton]: between("London", "Brighton"),
    [WrappedRoute.LondonToEdinburgh]: between("London", "Edinburgh"),
    [WrappedRoute.LandsEndToJohnOGroats]: between("Land's End", "John o' Groats"),
    [WrappedRoute.CaminoFrances]: {
      line: `That is about ${km} km, more than the Camino Francés (${routeKm} km).`,
      from: "Saint-Jean",
      to: "Santiago",
    },
    [WrappedRoute.ParisToRome]: between("Paris", "Rome"),
    [WrappedRoute.LisbonToBerlin]: between("Lisbon", "Berlin"),
    [WrappedRoute.NewYorkToBoston]: between("New York", "Boston"),
    [WrappedRoute.NewYorkToChicago]: between("New York", "Chicago"),
    [WrappedRoute.AppalachianTrail]: {
      line: `That is about ${km} km, more than the Appalachian Trail (${routeKm} km).`,
      from: "Springer Mountain",
      to: "Katahdin",
    },
    [WrappedRoute.NewYorkToLosAngeles]: between("New York", "Los Angeles"),
    [WrappedRoute.TorontoToMontreal]: between("Toronto", "Montreal"),
    [WrappedRoute.TorontoToVancouver]: between("Toronto", "Vancouver"),
    [WrappedRoute.TokyoToOsaka]: between("Tokyo", "Osaka"),
    [WrappedRoute.ShikokuPilgrimage]: {
      line: `That is about ${km} km, more than the Shikoku pilgrimage (${routeKm} km).`,
    },
    [WrappedRoute.SeoulToBusan]: between("Seoul", "Busan"),
  };
  const known = id ? words[id] : undefined;
  return known ?? { line: `That is about ${km} km.` };
}

/** The figure a growth slide names, with its thresholds in the story's unit. */
export function growthFigureName(
  id: WrappedGrowthFigure | undefined,
  unit: WrappedUnit | undefined
): string {
  const label = unitLabel(unit);
  switch (id) {
    case WrappedGrowthFigure.TimeInRange:
      return "Time in range";
    case WrappedGrowthFigure.TimeAbove:
      return `Time above ${glucoseText(180, unit)} ${label}`;
    case WrappedGrowthFigure.TimeVeryHigh:
      return `Time above ${glucoseText(250, unit)} ${label}`;
    case WrappedGrowthFigure.TimeBelow:
      return `Time below ${glucoseText(70, unit)} ${label}`;
    case WrappedGrowthFigure.Gmi:
      return "GMI";
    case WrappedGrowthFigure.Cv:
      return "Glucose variability (CV)";
    default:
      return "";
  }
}

export function deviceKindLabel(kind: WrappedDeviceKind | undefined): string {
  switch (kind) {
    case WrappedDeviceKind.Cgm:
      return "CGM";
    case WrappedDeviceKind.Pump:
      return "Pump";
    case WrappedDeviceKind.AidApp:
      return "AID app";
    default:
      return "Other";
  }
}

/** A zone's place name from its IANA id: "Australia/Perth" is "Perth". */
export function zonePlace(zone: string | undefined): string {
  const place = (zone ?? "").split("/").at(-1) ?? "";
  return place.replaceAll("_", " ");
}
