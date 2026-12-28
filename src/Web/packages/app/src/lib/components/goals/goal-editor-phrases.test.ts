import { describe, expect, it } from "vitest";
import {
  GoalAcceptRefusal,
  GoalFigureData,
  GoalSetRefusal,
  GoalUncheckableReason,
  FlagFactGlucose,
} from "@nocturne/api-client";
import { makeFacts, makeFigure } from "./goal-fixtures.js";
import {
  cannotAcceptLine,
  cannotSetLine,
  figureNote,
  goalRefusals,
  inForceLine,
  missingScopeLine,
  presetSetHeading,
  presetSource,
} from "./goal-editor-phrases.svelte.js";
import { unitLabel } from "./goal-phrases.svelte.js";

describe("the editor's words", () => {
  it("heads each preset set it knows, and names its source", () => {
    const [general, older] = makeFacts().presets;

    expect(presetSetHeading(general)).toBe("Consensus goals");
    expect(presetSource(general)).toBe("International consensus on time in range, 2019");
    expect(presetSetHeading(older)).toBe("For older or high-risk adults");
    expect(presetSource(older)).toBe(
      "International consensus on time in range, 2019, for older or high-risk adults"
    );
  });

  it("takes the API's source for a set it does not know", () => {
    const set = { id: "new-set", source: "A later consensus, 2031" };

    expect(presetSetHeading(set)).toBe("A later consensus, 2031");
    expect(presetSource(set)).toBe("A later consensus, 2031");
  });

  it("says which access a fact needs, by the scope's label", () => {
    expect(missingScopeLine("therapy.read")).toMatch(
      /^Not available\. Your access does not include ".+"\.$/
    );
    expect(missingScopeLine("no.such.scope")).toBe(
      "Not available. Your access does not include this data."
    );
  });

  it("tells an owner to set and any other reader to propose the next step of a goal in force", () => {
    expect(inForceLine(true)).toBe(
      "This measure has a goal in force. Set the next step from that goal."
    );
    expect(inForceLine(false)).toBe(
      "This measure has a goal in force. Propose the next step from that goal."
    );
  });

  it("notes a figure only where there is something to say about its data", () => {
    expect(figureNote(makeFigure())).toBeNull();
    expect(figureNote(makeFigure({ data: GoalFigureData.NoData, value: undefined }))).toBe(
      "No data in the last 14 days."
    );
    expect(figureNote(makeFigure({ data: GoalFigureData.TooLittleData, coverage: 41.2 }))).toBe(
      "Too little data. The sensor data covers 41% of the last 14 days."
    );
    expect(
      figureNote(makeFigure({ data: GoalFigureData.TooLittleData, coverage: undefined, days: 30 }))
    ).toBe("Too little data in the last 30 days.");
    expect(
      figureNote(
        makeFigure({
          data: undefined,
          value: undefined,
          uncheckable: GoalUncheckableReason.HistoryLimited,
        })
      )
    ).toBe("24 hours only. Progress over a period is not available.");
  });

  it("notes a figure over one day with day, not days", () => {
    expect(figureNote(makeFigure({ data: GoalFigureData.NoData, value: undefined, days: 1 }))).toBe(
      "No data in the last 1 day."
    );
    expect(
      figureNote(
        makeFigure({
          data: GoalFigureData.TooLittleData,
          coverage: undefined,
          days: 1,
        })
      )
    ).toBe("Too little data in the last 1 day.");
    expect(
      figureNote(
        makeFigure({
          data: GoalFigureData.TooLittleData,
          coverage: 41.2,
          days: 1,
        })
      )
    ).toBe("Too little data. The sensor data covers 41% of the last 1 day.");
  });

  it("has a sentence for every refusal the goals API codes", () => {
    const owner = goalRefusals(true);
    const proposer = goalRefusals(false);

    expect(Object.keys(owner).sort()).toEqual([
      "goal_active_for_fact",
      "goal_owner_only",
      "goal_predecessor_proposed",
      "goal_predecessor_replaced",
      "goal_too_many_proposals",
      "goal_wrong_state",
    ]);
    expect(owner.goal_active_for_fact).toBe(inForceLine(true));
    expect(proposer.goal_active_for_fact).toBe(inForceLine(false));
    expect(owner.goal_predecessor_replaced).toBe(
      "The goal that this step follows is no longer in force."
    );
  });

  it("has a sentence for each reason the API gives that a reader cannot accept a goal, and none without a reason", () => {
    expect(
      Object.values(GoalAcceptRefusal).map((reason) => [reason, cannotAcceptLine(reason)])
    ).toEqual([
      [GoalAcceptRefusal.NotProposed, "You cannot accept this goal. It is not a proposal."],
      [
        GoalAcceptRefusal.PredecessorReplaced,
        "You cannot accept this step. The goal that it follows is no longer in force.",
      ],
      [
        GoalAcceptRefusal.FactHasActiveGoal,
        "You cannot accept this proposal. This measure has a goal in force.",
      ],
      [GoalAcceptRefusal.NotOwner, "Only an owner of this site can accept a proposal."],
    ]);
    expect(cannotAcceptLine(undefined)).toBeNull();
  });

  it("tells only an owner on a credential that cannot act as one why they can only propose", () => {
    expect(cannotSetLine(GoalSetRefusal.OwnerNeedsOwnSession)).toBe(
      "You are an owner of this site. To set goals, sign in to this site."
    );
    expect(cannotSetLine(GoalSetRefusal.NotOwner)).toBeNull();
    expect(cannotSetLine(GoalSetRefusal.NoWriteAccess)).toBeNull();
    expect(cannotSetLine(undefined)).toBeNull();
  });

  it("labels a glucose fact with the reader's unit and any other fact with its own", () => {
    expect(unitLabel({ unit: "mg/dL", glucose: FlagFactGlucose.Level })).toBe("mg/dL");
    expect(unitLabel({ unit: "%" })).toBe("%");
    expect(unitLabel({})).toBe("");
  });
});
