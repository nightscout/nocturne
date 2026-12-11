import { errorCode, type ProblemCodeMessages } from "#lib/forms/submit-error.js";

/** The longest name a view may have. */
export const VIEW_NAME_MAX_LENGTH = 100;

const NAME_TAKEN = "people_view_name_taken";

/**
 * Whether a refused view write is refused for its name alone, the one refusal the name field is at
 * fault for.
 */
export function isNameTaken(err: unknown): boolean {
  return errorCode(err) === NAME_TAKEN;
}

/** What stops a new view at the limit. `limit` is the most views a viewer may hold. */
export function viewLimitMessage(limit: number): string {
  return `You have ${limit} views, the maximum. Delete a view to save a new view.`;
}

/** What a view must hold before it can be saved. */
export function nothingToKeepMessage(): string {
  return "First add a search, a filter or a sort, select Review, or change the columns.";
}

/**
 * Whether the list can be saved as a new view, or what stops it: nothing to keep, the limit, or the
 * demo.
 */
export type SaveAsNew = "ready" | "nothing" | "limit" | "demo";

/** Why a new view cannot be saved, said beside the disabled action. */
export function saveAsNewReason(state: SaveAsNew, limit: number): string | undefined {
  switch (state) {
    case "nothing":
      return nothingToKeepMessage();
    case "limit":
      return viewLimitMessage(limit);
    case "demo":
      return "You cannot save views in the demo.";
    default:
      return undefined;
  }
}

/**
 * What a refused view write says, by the API's problem code. `limit` is the most views a viewer may
 * hold.
 */
export function viewProblemMessages(limit: number): ProblemCodeMessages {
  return {
    [NAME_TAKEN]: "You have a view with this name. Use a different name.",
    people_view_limit_reached: viewLimitMessage(limit),
    people_view_order_mismatch: "Your views changed. Try again.",
  };
}
