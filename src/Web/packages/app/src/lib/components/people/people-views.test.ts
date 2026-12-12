import { describe, expect, it } from "vitest";
import {
  nothingToKeepMessage,
  saveAsNewReason,
  viewLimitMessage,
  viewProblemMessages,
} from "./people-views.svelte.js";

describe("why a new view cannot be saved", () => {
  it("gives no reason when it can", () => {
    expect(saveAsNewReason("ready", 20)).toBeUndefined();
  });

  it("says what to add first, the limit with its number, or that the demo keeps no views", () => {
    expect(saveAsNewReason("nothing", 20)).toBe(
      "First add a search, a filter or a sort, select Review, or change the columns."
    );
    expect(saveAsNewReason("nothing", 20)).toBe(nothingToKeepMessage());
    expect(saveAsNewReason("limit", 20)).toBe(
      "You have 20 views, the maximum. Delete a view to save a new view."
    );
    expect(saveAsNewReason("demo", 20)).toBe("You cannot save views in the demo.");
  });

  it("says the limit in the words the API's refusal of a view over the limit gets", () => {
    expect(viewProblemMessages(5).people_view_limit_reached).toBe(viewLimitMessage(5));
  });
});
