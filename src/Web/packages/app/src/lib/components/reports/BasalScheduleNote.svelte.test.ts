import { render } from "vitest-browser-svelte";
import { describe, expect, it } from "vitest";
import BasalScheduleNote from "./BasalScheduleNote.svelte";

describe("BasalScheduleNote", () => {
  it("gives the hours a basal total leaves out", async () => {
    const { container } = await render(BasalScheduleNote, { hours: 4.5, withheldHours: 0 });

    expect(container.textContent?.trim()).toBe("Basal schedule missing for 4.5 h");
  });

  it("says that a schedule is not shared, not that it is missing", async () => {
    const { container } = await render(BasalScheduleNote, { hours: 0, withheldHours: 4.5 });

    expect(container.textContent?.trim().replace(/\s+/g, " ")).toBe(
      "The basal schedule is not shared. This total does not include the basal of 4.5 h."
    );
  });

  it.each([0, undefined])("says nothing for %s hours", async (hours) => {
    const { container } = await render(BasalScheduleNote, { hours, withheldHours: hours });

    expect(container.textContent?.trim()).toBe("");
  });
});
