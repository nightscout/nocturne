// The words for the API's ids. Each function builds its strings per call, so wuchale reads them in
// the current locale.
import { onePlacePercent, wholePercent } from "#lib/utils/formatting.js";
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

/** A vessel as the end of "That fills about 40% of ...". */
export function vesselName(id: VesselId): string {
  switch (id) {
    case "teaspoon":
      return "a teaspoon";
    case "tablespoon":
      return "a tablespoon";
    case "espressoCup":
      return "an espresso cup";
    case "teacup":
      return "a teacup";
    case "mug":
      return "a mug";
    case "teapot":
      return "a teapot";
    case "kettle":
      return "a kettle";
    case "bucket":
      return "a bucket";
  }
}

/** A landmark as the end of "taller than ...". */
export function landmarkName(id: WrappedLandmark | undefined): string {
  switch (id) {
    case WrappedLandmark.BasketballHoop:
      return "a basketball hoop";
    case WrappedLandmark.LondonBus:
      return "a London bus";
    case WrappedLandmark.Giraffe:
      return "a giraffe";
    case WrappedLandmark.ChristTheRedeemer:
      return "Christ the Redeemer";
    case WrappedLandmark.NiagaraFalls:
      return "Niagara Falls";
    case WrappedLandmark.LeaningTowerOfPisa:
      return "the Leaning Tower of Pisa";
    case WrappedLandmark.TajMahal:
      return "the Taj Mahal";
    case WrappedLandmark.StatueOfLiberty:
      return "the Statue of Liberty";
    case WrappedLandmark.BigBen:
      return "Big Ben";
    case WrappedLandmark.SydneyHarbourBridge:
      return "the Sydney Harbour Bridge";
    case WrappedLandmark.GreatPyramid:
      return "the Great Pyramid of Giza";
    case WrappedLandmark.WashingtonMonument:
      return "the Washington Monument";
    case WrappedLandmark.EiffelTower:
      return "the Eiffel Tower";
    case WrappedLandmark.EmpireStateBuilding:
      return "the Empire State Building";
    case WrappedLandmark.BurjKhalifa:
      return "the Burj Khalifa";
    default:
      return "";
  }
}

export interface RouteName {
  /** The end of "more than ...". */
  phrase: string;
  /** The ends of the trail, when the route goes from one place to another. */
  from?: string;
  to?: string;
}

function between(from: string, to: string): RouteName {
  return { phrase: `the distance from ${from} to ${to}`, from, to };
}

export function routeName(id: WrappedRoute | undefined): RouteName {
  switch (id) {
    case WrappedRoute.Marathon:
      return { phrase: "a marathon" };
    case WrappedRoute.SydneyToCanberra:
      return between("Sydney", "Canberra");
    case WrappedRoute.SydneyToMelbourne:
      return between("Sydney", "Melbourne");
    case WrappedRoute.SydneyToBrisbane:
      return between("Sydney", "Brisbane");
    case WrappedRoute.SydneyToCairns:
      return between("Sydney", "Cairns");
    case WrappedRoute.PerthToSydney:
      return between("Perth", "Sydney");
    case WrappedRoute.AucklandToWellington:
      return between("Auckland", "Wellington");
    case WrappedRoute.CapeReingaToBluff:
      return between("Cape Reinga", "Bluff");
    case WrappedRoute.LondonToBrighton:
      return between("London", "Brighton");
    case WrappedRoute.LondonToEdinburgh:
      return between("London", "Edinburgh");
    case WrappedRoute.LandsEndToJohnOGroats:
      return between("Land's End", "John o' Groats");
    case WrappedRoute.CaminoFrances:
      return { phrase: "the Camino Francés", from: "Saint-Jean", to: "Santiago" };
    case WrappedRoute.ParisToRome:
      return between("Paris", "Rome");
    case WrappedRoute.LisbonToBerlin:
      return between("Lisbon", "Berlin");
    case WrappedRoute.NewYorkToBoston:
      return between("New York", "Boston");
    case WrappedRoute.NewYorkToChicago:
      return between("New York", "Chicago");
    case WrappedRoute.AppalachianTrail:
      return { phrase: "the Appalachian Trail", from: "Springer Mountain", to: "Katahdin" };
    case WrappedRoute.NewYorkToLosAngeles:
      return between("New York", "Los Angeles");
    case WrappedRoute.TorontoToMontreal:
      return between("Toronto", "Montreal");
    case WrappedRoute.TorontoToVancouver:
      return between("Toronto", "Vancouver");
    case WrappedRoute.TokyoToOsaka:
      return between("Tokyo", "Osaka");
    case WrappedRoute.ShikokuPilgrimage:
      return { phrase: "the Shikoku pilgrimage" };
    case WrappedRoute.SeoulToBusan:
      return between("Seoul", "Busan");
    default:
      return { phrase: "" };
  }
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
