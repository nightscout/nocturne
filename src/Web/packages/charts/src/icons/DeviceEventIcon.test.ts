import { render } from "svelte/server";
import { describe, expect, it } from "vitest";
import { DeviceEventType, LegacyConsumableKind } from "../enums.js";
import DeviceEventIcon from "./DeviceEventIcon.svelte";
import BatteryIcon from "./BatteryIcon.svelte";
import ReservoirIcon from "./ReservoirIcon.svelte";
import SensorIcon from "./SensorIcon.svelte";
import SiteChangeIcon from "./SiteChangeIcon.svelte";

type Props = { eventType?: string; renewal?: LegacyConsumableKind };

const markup = (props: Props) => render(DeviceEventIcon, { props }).body;
const paths = (body: string) => body.match(/ d="[^"]+"/g) ?? [];
const pathsOf = (props: Props) => paths(markup(props));
const sensor = paths(render(SensorIcon, { props: {} }).body);
const site = paths(render(SiteChangeIcon, { props: {} }).body);
const reservoir = paths(render(ReservoirIcon, { props: {} }).body);
const battery = paths(render(BatteryIcon, { props: {} }).body);

describe("DeviceEventIcon", () => {
  it("draws each renewal's icon, whatever kind of event renews it", () => {
    expect(new Set([sensor, site, reservoir, battery].map((p) => p.join()))).toHaveProperty(
      "size",
      4
    );
    expect(
      pathsOf({ eventType: DeviceEventType.PodChange, renewal: LegacyConsumableKind.Site })
    ).toEqual(site);
    expect(
      pathsOf({ eventType: DeviceEventType.CannulaChange, renewal: LegacyConsumableKind.Site })
    ).toEqual(site);
    expect(
      pathsOf({
        eventType: DeviceEventType.ReservoirChange,
        renewal: LegacyConsumableKind.Reservoir,
      })
    ).toEqual(reservoir);
    expect(
      pathsOf({
        eventType: DeviceEventType.PumpBatteryChange,
        renewal: LegacyConsumableKind.PumpBattery,
      })
    ).toEqual(battery);
    expect(
      pathsOf({ eventType: DeviceEventType.SensorChange, renewal: LegacyConsumableKind.Sensor })
    ).toEqual(sensor);
  });

  it("draws a stored kind this version does not know as a question mark", () => {
    expect(markup({ eventType: DeviceEventType.Unknown })).toContain("lucide-circle-question-mark");
  });

  it("draws no other kind as a question mark", () => {
    for (const eventType of [DeviceEventType.SensorStop, DeviceEventType.ProfileSwitch]) {
      expect(markup({ eventType })).not.toContain("lucide-circle-question-mark");
    }
  });

  it("keeps the sensor icon for an event that renews nothing", () => {
    expect(sensor).not.toHaveLength(0);
    expect(pathsOf({ eventType: DeviceEventType.SensorStop })).toEqual(sensor);
    expect(pathsOf({})).toEqual(sensor);
  });
});
