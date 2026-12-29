import { z } from "zod";
import { TIME_RANGES, counts, track, type GuideRoute, type TimeRange } from "#lib/analytics.js";
import { TICK_MS } from "../engaged.js";
import { TIMES_KEY } from "./ids.js";
import type { Chapter, Plan, PlanStep, Selections } from "./plan.js";
import { isDone, isFinished } from "./progress.js";

const MINUTE = 60_000;
/** The end of each range but the last one. */
const ENDS = [5, 15, 60, 4 * 60, 24 * 60, 7 * 24 * 60].map((minutes) => minutes * MINUTE);

export function rangeOf(ms: number): TimeRange {
  const index = ENDS.findIndex((end) => ms < end);
  return TIME_RANGES[index === -1 ? ENDS.length : index];
}

export function routeOf({ start, hasSite, hosting }: Selections): GuideRoute {
  if (hasSite) return start === "nightscout" ? "both" : "nocturne";
  return `${start}-${hosting ?? "open"}`;
}

const Span = z.object({
  from: z.number().optional(),
  active: z.number(),
  ended: z.boolean().default(false),
});
type Span = z.infer<typeof Span>;
const Saved = z.object({ plan: Span.optional(), chapters: z.record(z.string(), Span) });

/**
 * What the guide counts of a plan, and how long its parts take. The times stay in this browser and
 * leave it only as a range. Each thing counts one time for a plan, also after a changed answer.
 * What was only opened, and not finished, can count again after `resume`.
 */
export class GuidePace {
  private saved: z.infer<typeof Saved> = { chapters: {} };

  /** Browser only. Reads the times, also when another tab changed them. */
  start(): void {
    try {
      const raw = localStorage.getItem(TIMES_KEY);
      this.saved = Saved.safeParse(JSON.parse(raw ?? "null")).data ?? { chapters: {} };
    } catch {
      // Storage is blocked, and then the site counts nothing.
    }
  }

  /**
   * Follows a plan that is not new here: from another device, or from before the person turned the
   * count on. What it has already does not count again, and nobody knows its times.
   */
  resume({ chapters }: Plan, done: readonly string[], mapped: boolean): void {
    this.clear();
    const known = chapters.filter(({ steps }) => steps.some((step) => isDone(step, done)));
    const ended = (chapter: Chapter) => ({ active: 0, ended: isFinished(chapter, done) });
    const reading = known.find(({ id }) => id === "first-reading");
    this.saved = {
      ...(mapped ? { plan: reading ? ended(reading) : { active: 0, ended: false } } : {}),
      chapters: Object.fromEntries(known.map((chapter) => [chapter.id, ended(chapter)])),
    };
    this.save();
  }

  /** Nothing is counted yet, or the person turned the count off and on again on another page. */
  get isEmpty(): boolean {
    return !this.saved.plan && Object.keys(this.saved.chapters).length === 0;
  }

  planned(selections: Selections): void {
    if (this.saved.plan || !counts()) return;
    this.saved.plan = { from: Date.now(), active: 0, ended: false };
    this.save();
    track("Guide Plan", { route: routeOf(selections) });
  }

  /** A person opened a step of the part. */
  began({ id }: Pick<Chapter, "id">, selections: Selections): void {
    if (this.saved.chapters[id] || !counts()) return;
    this.saved.chapters[id] = { from: Date.now(), active: 0, ended: false };
    this.save();
    track("Guide Chapter Start", { chapter: id, route: routeOf(selections) });
  }

  /** One more second that the person used a step of the part. `save` keeps it. */
  tick({ id }: Pick<Chapter, "id">): void {
    const chapter = this.saved.chapters[id];
    if (chapter && !chapter.ended) chapter.active += TICK_MS;
    if (this.saved.plan && !this.saved.plan.ended) this.saved.plan.active += TICK_MS;
  }

  finished({ id }: Pick<Chapter, "id">, selections: Selections): void {
    const chapter = this.saved.chapters[id];
    if (chapter && !chapter.ended && counts()) {
      chapter.ended = true;
      const about = { chapter: id, route: routeOf(selections) };
      track("Guide Chapter Finish", { ...about, ...timesOf(chapter) });
    }
    this.save();
  }

  /** The person saw glucose in Nocturne. */
  sawGlucose(selections: Selections): void {
    const { plan } = this.saved;
    if (plan?.ended || !counts()) return;
    const times = plan ? timesOf(plan) : {};
    this.saved.plan = { active: 0, ...plan, ended: true };
    this.save();
    track("Guide Glucose", { route: routeOf(selections), ...times });
  }

  stuck({ kind, product }: PlanStep, { id }: Pick<Chapter, "id">, selections: Selections): void {
    track("Guide Stuck", {
      chapter: id,
      step: kind,
      ...(product ? { product } : {}),
      route: routeOf(selections),
    });
  }

  clear(): void {
    this.saved = { chapters: {} };
    try {
      localStorage.removeItem(TIMES_KEY);
    } catch {
      // See start.
    }
  }

  /** Saves the seconds of `tick`. */
  save(): void {
    if (!counts() || this.isEmpty) return;
    try {
      localStorage.setItem(TIMES_KEY, JSON.stringify(this.saved));
    } catch {
      // See start.
    }
  }
}

const timesOf = ({ from, active }: Span): Record<string, string> =>
  from === undefined ? {} : { active: rangeOf(active), total: rangeOf(Date.now() - from) };
