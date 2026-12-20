import { render } from "svelte/server";
import { describe, expect, it } from "vitest";
import { DeviceEventType } from "../enums.js";
import DeviceEventIcon from "./DeviceEventIcon.svelte";

const markup = (eventType: string) =>
  render(DeviceEventIcon, { props: { eventType } }).body;

describe("DeviceEventIcon", () => {
  it("draws a stored kind this version does not know as a question mark", () => {
    expect(markup(DeviceEventType.Unknown)).toContain(
      "lucide-circle-question-mark",
    );
  });

  it("draws no other kind as a question mark", () => {
    for (const kind of [
      DeviceEventType.SensorStart,
      DeviceEventType.SiteChange,
      DeviceEventType.ProfileSwitch,
    ]) {
      expect(markup(kind)).not.toContain("lucide-circle-question-mark");
    }
  });

  it("keeps the sensor icon for an event with no kind", () => {
    const paths = (body: string) => body.match(/ d="[^"]+"/g) ?? [];
    const sensor = paths(markup(DeviceEventType.SensorStart));
    expect(sensor).not.toHaveLength(0);
    expect(paths(render(DeviceEventIcon, { props: {} }).body)).toEqual(sensor);
  });
});
