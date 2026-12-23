import { render } from "vitest-browser-svelte";
import { describe, expect, it } from "vitest";
import BasalScheduleNote from "./BasalScheduleNote.svelte";

describe("BasalScheduleNote", () => {
  it("gives the hours a basal total leaves out", async () => {
    const { container } = await render(BasalScheduleNote, { hours: 4.5 });

    expect(container.textContent?.trim()).toBe("Basal schedule missing for 4.5 h");
  });

  it.each([0, undefined])("says nothing for %s hours", async (hours) => {
    const { container } = await render(BasalScheduleNote, { hours });

    expect(container.textContent?.trim()).toBe("");
  });
});
