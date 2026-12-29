import {
  GoalAcceptRefusal,
  GoalFigureData,
  GoalSetRefusal,
  type GoalFigure,
  type GoalPresetSet,
} from "@nocturne/api-client";
import { scopeLabels } from "#lib/constants/scope-labels.svelte.js";
import type { ProblemCodeMessages } from "#lib/forms/submit-error.js";
import { wholePercent } from "#lib/utils/formatting.js";
import { plural } from "#lib/utils/plural.js";
import { uncheckableLine } from "./goal-phrases.svelte.js";

/**
 * The heading of a preset set, by the set's stable id; a set this page does not know takes its
 * source as heading.
 */
export function presetSetHeading(set: Pick<GoalPresetSet, "id" | "source">): string {
  switch (set.id) {
    case "consensus-2019":
      return "Consensus goals";
    case "consensus-2019-older-or-high-risk":
      return "For older or high-risk adults";
    default:
      return set.source;
  }
}

/**
 * The source a preset names, by the set's stable id; the API's name for a set this page does not
 * know.
 */
export function presetSource(set: Pick<GoalPresetSet, "id" | "source">): string {
  switch (set.id) {
    case "consensus-2019":
      return "International consensus on time in range, 2019";
    case "consensus-2019-older-or-high-risk":
      return "International consensus on time in range, 2019, for older or high-risk adults";
    default:
      return set.source;
  }
}

/** Why the reader cannot write a goal on a fact whose data their access does not include. */
export function missingScopeLine(scope: string): string {
  const labels: Record<string, string> = scopeLabels();
  const label = labels[scope];
  return label
    ? `Not available. Your access does not include "${label}".`
    : "Not available. Your access does not include this data.";
}

/** Why a fact with a goal in force takes no new goal, and what the reader can do instead. */
export function inForceLine(isOwner: boolean): string {
  return isOwner
    ? "This measure has a goal in force. Set the next step from that goal."
    : "This measure has a goal in force. Propose the next step from that goal.";
}

/**
 * What the preview states in place of the value now, or null when it has a value to show without a
 * note.
 */
export function figureNote(figure: GoalFigure): string | null {
  const unchecked = uncheckableLine(figure);
  if (unchecked) return unchecked;
  switch (figure.data) {
    case GoalFigureData.NoData:
      return plural(figure.days, ["No data in the last # day.", "No data in the last # days."]);
    case GoalFigureData.TooLittleData:
      return figure.coverage == null
        ? plural(figure.days, [
            "Too little data in the last # day.",
            "Too little data in the last # days.",
          ])
        : `Too little data. The sensor data covers ${wholePercent(figure.coverage)} of the last ${plural(figure.days, ["# day", "# days"])}.`;
    default:
      return null;
  }
}

/**
 * The sentences for the refusals the goals API codes, as a reader who sets (`isOwner`) or proposes
 * reads them.
 */
export function goalRefusals(isOwner: boolean): ProblemCodeMessages {
  return {
    goal_active_for_fact: inForceLine(isOwner),
    goal_predecessor_replaced: "The goal that this step follows is no longer in force.",
    goal_predecessor_proposed:
      "The goal that this step follows is a proposal. An owner of this site must accept that proposal first.",
    goal_wrong_state: "The goal changed after this page got it. Try again.",
    goal_too_many_proposals:
      "You have too many proposals that wait for an answer. An owner of this site must answer one first.",
    goal_owner_only: "Only an owner of this site can accept, decline or retire a goal.",
  };
}

/**
 * The sentence for each reason the API gives that the reader cannot accept a goal. An owner can
 * still decline it.
 */
const CANNOT_ACCEPT: Record<GoalAcceptRefusal, string> = {
  [GoalAcceptRefusal.NotProposed]: "You cannot accept this goal. It is not a proposal.",
  [GoalAcceptRefusal.PredecessorReplaced]:
    "You cannot accept this step. The goal that it follows is no longer in force.",
  [GoalAcceptRefusal.FactHasActiveGoal]:
    "You cannot accept this proposal. This measure has a goal in force.",
  [GoalAcceptRefusal.NotOwner]: "Only an owner of this site can accept a proposal.",
};

/** Why the reader cannot accept a goal, as the API's reason says; null when the API gives none. */
export function cannotAcceptLine(reason: GoalAcceptRefusal | undefined): string | null {
  return reason ? CANNOT_ACCEPT[reason] : null;
}

/**
 * What the page tells a reader who can only propose, from the API's reason. Only an owner on a
 * credential that cannot act as one gets a sentence: any other reader who proposes has nothing to
 * do about it.
 */
export function cannotSetLine(reason: GoalSetRefusal | undefined): string | null {
  return reason === GoalSetRefusal.OwnerNeedsOwnSession
    ? "You are an owner of this site. To set goals, sign in to this site."
    : null;
}
