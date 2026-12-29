import { render } from "vitest-browser-svelte";
import { describe, it, expect, vi } from "vitest";
import { SiteChangeIcon } from "@nocturne/charts/icons";
import { DeviceEventType, LegacyConsumableKind } from "#lib/api/index.js";
import Harness from "./DeviceEventMarkerHarness.test.svelte";
import MarkersHarness from "./DeviceEventMarkersHarness.test.svelte";

const pathsIn = (container: Element | null) =>
  [...(container?.querySelectorAll("path") ?? [])].map((p) => p.getAttribute("d"));

/** An inferred sensor start reads apart from a recorded one at a glance: its ring is dashed. */
describe("DeviceEventMarker", () => {
  it("draws an inferred event's ring dashed", async () => {
    const { container } = await render(Harness, { isInferred: true });

    expect(container.querySelector("circle")?.getAttribute("stroke-dasharray")).toBeTruthy();
    expect(container.querySelector("g[data-inferred]")).not.toBeNull();
  });

  it("draws the icon of what the event renews, not of its kind", async () => {
    const site = pathsIn((await render(SiteChangeIcon, {})).container);
    const { container } = await render(Harness, { renewal: LegacyConsumableKind.Site });

    expect(site).not.toHaveLength(0);
    expect(pathsIn(container)).toEqual(site);
  });

  it("draws a recorded event's ring solid", async () => {
    const { container } = await render(Harness, {});

    expect(container.querySelector("circle")?.hasAttribute("stroke-dasharray")).toBe(false);
    expect(container.querySelector("g[data-inferred]")).toBeNull();
  });
});

describe("DeviceEventMarkers", () => {
  it("opens the record of the event that is clicked", async () => {
    const onMarkerClick = vi.fn();
    const { container } = await render(MarkersHarness, {
      markers: [
        {
          time: new Date("2026-01-01T00:30:00Z"),
          eventType: DeviceEventType.SiteChange,
          color: "var(--insulin-bolus)",
          treatmentId: "upload1",
          recordId: "event1",
        },
      ],
      onMarkerClick,
    });

    await expect.poll(() => container.querySelector("g.cursor-pointer")).not.toBeNull();
    container
      .querySelector("g.cursor-pointer")!
      .dispatchEvent(new MouseEvent("click", { bubbles: true }));

    expect(onMarkerClick).toHaveBeenCalledExactlyOnceWith(
      "event1",
      new Date("2026-01-01T00:30:00Z")
    );
  });

  it("draws each marker with the icon of what it renews", async () => {
    const site = pathsIn((await render(SiteChangeIcon, {})).container);
    const { container } = await render(MarkersHarness, {
      markers: [
        {
          time: new Date("2026-01-01T00:30:00Z"),
          eventType: DeviceEventType.SensorStart,
          renewal: LegacyConsumableKind.Site,
          color: "var(--insulin-bolus)",
        },
      ],
    });

    expect(site).not.toHaveLength(0);
    await expect.poll(() => pathsIn(container.querySelector("foreignObject"))).toEqual(site);
  });
});
