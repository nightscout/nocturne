import { GoalState, type CustomReportRunResponse, type GoalsResponse } from "@nocturne/api-client";
import { getGoals } from "#lib/api/generated/goals.generated.remote.js";
import { getGoalTrajectory } from "#lib/api/goal-trajectory.remote.js";
import { trajectoryRequest } from "./goal-trajectory-spec.js";
import { settled } from "./settled.js";

/** What the server's render of the Goals page starts with: a server's query holds no `current`. */
export interface GoalsFirstRead {
  goals: { value?: GoalsResponse; error?: unknown };
  /** The goal the render selects, where its chart was read. */
  goalId?: string;
  run?: { value?: CustomReportRunResponse; error?: unknown };
}

/**
 * Reads the goals, and the chart of the goal the page's first render selects. The route's load
 * calls it, and no component: a component that awaits is an async component in the browser too, and
 * a state change that follows a goal write's refresh then overlaps the update the refresh started
 * ("Batch has scheduled effects").
 */
export async function readGoalsFirst(): Promise<GoalsFirstRead> {
  const goals = await settled(getGoals());
  const first = goals.value?.goals.find((goal) => goal.state === GoalState.Active);
  if (!first || first.uncheckable) return { goals };
  return {
    goals,
    goalId: first.id,
    run: await settled(getGoalTrajectory(trajectoryRequest(first))),
  };
}
