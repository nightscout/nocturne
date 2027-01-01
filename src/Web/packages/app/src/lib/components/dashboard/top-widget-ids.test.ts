import { describe, expect, it } from "vitest";
import { WidgetId } from "@nocturne/api-client";
import { widgetsBesideCurrentGlucose } from "./top-widget-ids";

const { BgDelta, TirChart, Tdd, Clock } = WidgetId;

describe("the widgets beside a reading that the page shows on its own", () => {
  it.each([
    [
      [TirChart, Tdd, BgDelta],
      [TirChart, Tdd],
    ],
    [[BgDelta], []],
    // The fourth is not on a wide page either.
    [
      [BgDelta, TirChart, Tdd, Clock],
      [TirChart, Tdd],
    ],
    [["gone", Clock], [Clock]],
    [undefined, []],
  ])("of %j are %j", (ids, beside) => {
    expect(widgetsBesideCurrentGlucose(ids)).toEqual(beside);
  });
});
