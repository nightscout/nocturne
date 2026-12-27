import { render } from "vitest-browser-svelte";
import { afterEach, describe, expect, it } from "vitest";
import { getLocalTimeZone, resetLocalTimeZone, setLocalTimeZone } from "@internationalized/date";
import { page as pageState } from "$app/state";
import TimeZoneLine from "./TimeZoneLine.svelte";

const text = async (patient: string | null, viewer: string) => {
  pageState.data = { reportTimeZone: patient };
  setLocalTimeZone(viewer);
  const screen = await render(TimeZoneLine);
  return screen.container.textContent;
};

afterEach(() => {
  pageState.data = {};
  resetLocalTimeZone();
});

describe("TimeZoneLine", () => {
  it("names the patient's zone to a viewer in another one", async () => {
    expect(await text("Asia/Tokyo", "Europe/Berlin")).toBe(
      "Dates and times are in the Asia/Tokyo time zone."
    );
  });

  it("says nothing to a viewer on the patient's clock", async () => {
    expect(await text("Asia/Tokyo", "Asia/Tokyo")).toBe("");
    expect(await text("Europe/Paris", "Europe/Berlin")).toBe("");
  });

  it("says nothing where the patient's zone is not known", async () => {
    expect(await text(null, "Europe/Berlin")).toBe("");
    expect(getLocalTimeZone()).toBe("Europe/Berlin");
  });
});
