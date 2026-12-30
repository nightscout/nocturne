import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  BodySite,
  SiteArrow,
  SitePlacementKind,
  SiteZoneState,
  type SiteRotationState,
} from "#lib/api/index.js";
import SitePicker from "./SitePicker.svelte";
import { SITE_MAP } from "./site-fixtures";

const map = vi.hoisted(() => ({ state: undefined as unknown, failure: undefined as unknown }));
vi.mock("#lib/api/generated/siteRotations.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getSiteZones: () => remoteQuery(() => map.state, { error: () => map.failure }),
  };
});

const show = (state: SiteRotationState) => (map.state = state);
const zone = (name: RegExp) => page.getByRole("button", { name });

async function open(kind = SitePlacementKind.InfusionSite) {
  const picked = { value: null as unknown };
  await render(SitePicker, {
    kind,
    get value() {
      return picked.value as null;
    },
    set value(next) {
      picked.value = next;
    },
  });
  return picked;
}

describe("SitePicker", () => {
  beforeEach(() => {
    show(SITE_MAP);
    map.failure = undefined;
    return page.viewport(1024, 800);
  });

  it("selects nothing at the start, and marks the suggested place", async () => {
    const picked = await open();

    await expect.element(page.getByTestId("suggested-zone")).toBeInTheDocument();
    expect(page.getByTestId("selected-zone").elements()).toHaveLength(0);
    expect(picked.value).toBeNull();
  });

  it("takes the suggestion with one button", async () => {
    const picked = await open();
    await page.getByRole("button", { name: "Use Left buttock" }).click();
    expect(picked.value).toEqual({ zone: BodySite.BackLeftButtock });
  });

  it("says when the suggested place still rests", async () => {
    show({ ...SITE_MAP, suggestedIsResting: true });
    await open();
    await expect
      .element(page.getByText("No place that you use has rested long enough.", { exact: false }))
      .toBeVisible();
  });

  it("names the state of each place, with the day a rest ends", async () => {
    await open();
    await expect.element(zone(/^Left lower abdomen, front: In use$/)).toBeInTheDocument();
    await expect
      .element(zone(/^Right lower abdomen, front: resting until .*30.*/))
      .toBeInTheDocument();
  });

  it("shows a place that is not usual only when asked", async () => {
    await open();
    expect(zone(/^Left upper chest/).elements()).toHaveLength(0);
    await page.getByRole("button", { name: "Show all places" }).click();
    await expect.element(zone(/^Left upper chest: Not used$/)).toBeInTheDocument();
  });

  it("selects a place on the map, which the list then names", async () => {
    const picked = await open();
    await zone(/^Right lower abdomen, front/).click();
    expect(picked.value).toEqual({ zone: BodySite.FrontRightLowerAbdomen });
  });

  it("turns to the view of what is suggested, and to the other one with a button", async () => {
    await page.viewport(390, 800);
    await open();
    const back = page.getByRole("button", { name: "Back", exact: true });
    await expect.element(back).toHaveAttribute("aria-pressed", "true");
    await expect.element(zone(/^Left buttock/).first()).toBeVisible();
    await page.getByRole("button", { name: "Front", exact: true }).click();
    await expect.element(back).toHaveAttribute("aria-pressed", "false");
    await zone(/^Right lower abdomen, front/).click();
    await expect
      .element(page.getByRole("button", { name: "Front", exact: true }))
      .toHaveAttribute("aria-pressed", "true");
  });

  it("calls a stored place that the map does not have by the name an app gave it", async () => {
    await render(SitePicker, {
      kind: SitePlacementKind.InfusionSite,
      value: { zone: BodySite.Other },
      stored: { bodySite: BodySite.Other, rawBodySite: "Left Earlobe" },
    });
    await expect.element(page.getByText("Left Earlobe")).toBeVisible();
  });

  it("selects a small place by a tap beside its shape, and none by a tap on the navel", async () => {
    show({
      ...SITE_MAP,
      zones: Object.values(BodySite)
        .filter((name) => name !== BodySite.Other)
        .map((name) => ({ zone: name, isTypical: true, state: SiteZoneState.NotUsed })),
    });
    const picked = await open();
    await page.getByTestId("navel").click();
    expect(picked.value).toBeNull();
    const arm = zone(/^Right upper arm, side/);
    await arm.getByTestId("touch-area").click({ position: { x: 2, y: 2 } });
    expect(picked.value).toEqual({ zone: BodySite.SideRightUpperArm });
  });

  it("says that the place can wait when the map does not load", async () => {
    map.state = undefined;
    map.failure = new Error("down");
    await open();
    await expect
      .element(page.getByText("You can record the place later.", { exact: false }))
      .toBeVisible();
  });

  it("offers an arrow for a set, with what it can be, and none for an injection", async () => {
    const value = { zone: BodySite.BackLeftButtock, arrow: SiteArrow.Up };
    const screen = await render(SitePicker, { kind: SitePlacementKind.InfusionSite, value });
    await expect.element(page.getByLabelText("Arrow (optional)")).toBeVisible();
    await expect.element(page.getByText(/place within the zone, or the way/)).toBeVisible();
    await screen.rerender({ kind: SitePlacementKind.Injection, value });
    await expect.element(page.getByLabelText("Arrow (optional)")).not.toBeInTheDocument();
  });

  it("draws no state for a viewer who sees only recent history", async () => {
    show({
      historyLimited: true,
      zones: [
        { zone: BodySite.BackLeftButtock, isTypical: true, state: SiteZoneState.InUse },
        { zone: BodySite.BackRightButtock, isTypical: true },
      ],
    });
    await open();
    await expect.element(zone(/^Right buttock$/)).toBeInTheDocument();
    expect(page.getByTestId("suggested-zone").elements()).toHaveLength(0);
  });
});
