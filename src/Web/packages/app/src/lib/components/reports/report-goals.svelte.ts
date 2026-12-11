import { page } from "$app/state";
import type { GoalView } from "@nocturne/api-client";
import { getGoals } from "#lib/api/generated/goals.generated.remote.js";
import { satisfiesScope } from "#lib/authorization/scopes.js";
import { figureNote, figurePin, type GoalFact, type ReportRange } from "./goal-note.svelte.js";
import { setReportPrintPreparation } from "./print/report-print.svelte.js";

const NO_GOALS: readonly GoalView[] = [];

/**
 * The person's goals for a report's figure notes, as terms only: a note needs no progress, so the
 * API reads and audits nothing for it. Call during component initialisation.
 *
 * Only a signed-in reader with `reports.read` reads goals: the API refuses share and guest links. A
 * failed read leaves every figure on its consensus target. A print waits for the goals, so the
 * printed notes are the ones on screen.
 */
export function reportGoals() {
  const readsGoals = $derived(
    page.data.user != null && satisfiesScope(page.data.effectivePermissions ?? [], "reports.read")
  );
  const query = $derived(readsGoals ? getGoals({ progress: false }) : undefined);
  const goals = $derived.by((): readonly GoalView[] | undefined => {
    if (!query || query.error != null) return NO_GOALS;
    return query.current?.goals;
  });

  setReportPrintPreparation(async () => {
    await Promise.allSettled([query]);
  });

  return {
    /**
     * The note under the figure of `fact`: its goal where one is in force, else `fallback`; none
     * while reading.
     */
    note: (fact: GoalFact, report: ReportRange, fallback?: string) =>
      figureNote(goals, fact, report, Date.now(), fallback),
    /**
     * The pin under the figure of `fact`, whose value is `figure`: its goal where one is in force,
     * else none.
     */
    pin: (fact: GoalFact, figure: number | undefined) => figurePin(goals, fact, figure),
  };
}
