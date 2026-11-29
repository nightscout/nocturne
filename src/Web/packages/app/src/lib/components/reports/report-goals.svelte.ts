import { page } from "$app/state";
import type { GoalView } from "@nocturne/api-client";
import { getGoals } from "#lib/api/generated/goals.generated.remote.js";
import { satisfiesScope } from "#lib/authorization/scopes.js";
import { figureNote, type GoalFact } from "./goal-note.svelte.js";
import { setReportPrintPreparation } from "./print/report-print.svelte.js";

/**
 * The person's goals for a report's figure notes. Call during component initialisation. A reader without
 * `reports.read` reads no goals, and a failed read leaves every figure on its consensus target. A print waits for the
 * goals, so the printed notes are the ones on screen.
 */
export function reportGoals() {
  const readsGoals = $derived(satisfiesScope(page.data.effectivePermissions ?? [], "reports.read"));
  const query = $derived(readsGoals ? getGoals() : undefined);
  const goals = $derived<readonly GoalView[]>(query?.current?.goals ?? []);

  setReportPrintPreparation(async () => {
    await Promise.allSettled([query]);
  });

  return {
    /** The note under the figure of `fact`: its goal where one is in force, else `fallback`. */
    note: (fact: GoalFact, reportDays: number, fallback?: string) => figureNote(goals, fact, reportDays, fallback),
  };
}
