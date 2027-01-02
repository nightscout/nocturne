import {
  NIGHTSCOUT_OFF,
  setUpBy,
  type Chapter,
  type ChapterId,
  type Plan,
  type PlanStep,
} from "./plan.js";
import { product as productOf, type ProductId } from "./products.js";

/**
 * Nothing waits for it, and the guide never offers it as the next part. That ends when Nightscout
 * is off and the account that takes its place is not on: Nocturne then gets no doses.
 */
export const isExtra = ({ id, steps, nightscoutComesBack }: Chapter, done: readonly string[]) =>
  id === "turn-off-nightscout" &&
  !(
    !nightscoutComesBack &&
    done.includes(NIGHTSCOUT_OFF) &&
    steps.some((step) => step.product !== "nightscout" && !isDone(step, done))
  );

export const isDone = ({ id }: PlanStep, done: readonly string[]) => done.includes(id);

/** A part with nothing to do, such as one that waits, is not finished. */
export const isFinished = ({ status, steps }: Chapter, done: readonly string[]) =>
  status === "to-do" && steps.every((step) => isDone(step, done));

/** Something is left in it: a step to do, or a question to answer. */
export const isLeft = ({ asks, steps }: Chapter, done: readonly string[]) =>
  asks.length > 0 || steps.some((step) => !isDone(step, done));

/** What a person cannot do now, whatever they did before. */
export const waiting = (plan: Plan): Chapter[] =>
  plan.chapters.filter(({ status, notYet }) => status === "not-yet" || notYet.length > 0);

/**
 * No known way brings the glucose of the sensor. A part that waits for something else, such as a
 * new owner, has a way.
 */
export const lacksGlucose = (plan: Plan): boolean =>
  plan.chapters.some(
    ({ id, waitsFor }) =>
      (id === "first-reading" || id === "glucose") && waitsFor.includes("glucose")
  );

/** What a line of the picture is about: a product, the site, or the meter that a person reads. */
export type Connection = ProductId | "nocturne" | "meter";

const chapterOf = (plan: Plan, id: ChapterId) => plan.chapters.find((chapter) => chapter.id === id);

/** What gives the person the first reading. A meter has no product. */
export const firstSource = (plan: Plan): ProductId | undefined =>
  chapterOf(plan, "first-reading")?.steps.find(({ kind }) => kind === "check-glucose")?.product;

/** The parts that prepare a connection or look at it, and do not make it. */
const AROUND: readonly ChapterId[] = ["get-ready", "site", "first-reading", "import"];
const isAboutTheEnd = ({ id }: Chapter, { product }: PlanStep) =>
  id === "turn-off-nightscout" && product === "nightscout";

/**
 * What is prepared outside Nocturne, and what is connected. The source of the first reading is
 * connected when the person saw that reading, and not before.
 */
export function connections(
  plan: Plan,
  done: readonly string[]
): { ready: ReadonlySet<Connection>; connected: ReadonlySet<Connection> } {
  const ready = new Set<Connection>();
  const connected = new Set<Connection>();
  const allDone = (steps: PlanStep[]) =>
    steps.length > 0 && steps.every((step) => isDone(step, done));
  const about = (chapters: readonly Chapter[], product: ProductId) =>
    chapters.flatMap(({ steps }) => steps).filter((step) => setUpBy(step).includes(product));

  const first = firstSource(plan);
  const reading = chapterOf(plan, "first-reading");
  const hasReading = reading !== undefined && isFinished(reading, done);
  const site = chapterOf(plan, "site");
  const prepared = plan.chapters.filter(({ id }) => id === "get-ready");
  const making = plan.chapters
    .filter(({ id }) => !AROUND.includes(id))
    .map((chapter) => ({
      ...chapter,
      steps: chapter.steps.filter((step) => !isAboutTheEnd(chapter, step)),
    }));

  const products = plan.chapters.flatMap(({ steps }) => steps.flatMap(setUpBy));
  for (const product of products) {
    if (allDone(about(prepared, product))) ready.add(product);
    if (product === first || !allDone(about(making, product))) continue;
    // A screen has nothing to show before the first reading.
    if (hasReading || productOf(product).role !== "view") connected.add(product);
    else ready.add(product);
  }
  if (site && isFinished(site, done)) ready.add("nocturne");
  if (hasReading) {
    connected.add("nocturne");
    connected.add(first ?? "meter");
  }
  if (done.includes(NIGHTSCOUT_OFF)) connected.delete("nightscout");
  return { ready, connected };
}
