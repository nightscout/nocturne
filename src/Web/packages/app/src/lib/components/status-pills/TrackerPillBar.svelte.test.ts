import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import {
  SitePlacementKind,
  TrackerCategory,
  type TrackerDefinitionDto,
  type TrackerInstanceDto,
} from "@nocturne/api-client";
import { page as pageState } from "$app/state";
import TrackerPillBar from "./TrackerPillBar.svelte";

const needed = vi.hoisted(() => ({ runs: [] as unknown[], reads: vi.fn(), toast: vi.fn() }));
vi.mock("svelte-sonner", () => ({ toast: { error: needed.toast, success: vi.fn() } }));
vi.mock("#lib/api/generated/sitePlacements.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getSitePlacements: () => remoteQuery(() => ({ data: [] })),
    createSitePlacement: remoteCommand(async () => ({})),
  };
});
vi.mock("#lib/api/generated/siteRotations.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  const { SITE_MAP } = await import("#lib/components/sites/site-fixtures.js");
  return {
    getRunsWithoutSite: () => remoteQuery(() => needed.runs, { refresh: needed.reads }),
    getSiteZones: () => remoteQuery(() => SITE_MAP),
  };
});

const HOUR = 3600_000;
const now = Date.UTC(2026, 9, 25, 12, 0, 0);

const DEFINITION: TrackerDefinitionDto = {
  id: "def",
  name: "Infusion Site",
  category: TrackerCategory.Cannula,
  lifespanHours: 72,
};

const run = (shownFrom: number): TrackerInstanceDto => ({
  id: "run",
  definitionId: "def",
  definitionName: "Infusion Site",
  startedAt: new Date(now - 30 * HOUR).toISOString(),
  ageHours: 30,
  shownFrom: new Date(shownFrom).toISOString(),
});

const pill = () => page.getByRole("button", { name: /Infusion Site/ });

describe("the site of a tracker", () => {
  const addSite = () => page.getByRole("button", { name: "Add body site" });
  const open = async (permissions: string[]) => {
    pageState.data = { effectivePermissions: permissions };
    await render(TrackerPillBar, {
      instances: [run(now - HOUR)],
      definitions: [DEFINITION],
      now,
    });
    await pill().click();
    await expect.element(page.getByTestId("tracker-pill-popover")).toBeVisible();
  };

  beforeEach(() => {
    needed.runs = [{ trackerInstanceId: "run", kind: SitePlacementKind.InfusionSite }];
  });

  it("can be added from its pill while it is not recorded", async () => {
    await open(["*"]);
    await addSite().click();
    await expect.element(page.getByTestId("site-dialog")).toBeVisible();
  });

  it("is asked for again once it is saved and the dialog is gone", async () => {
    needed.reads.mockClear();
    needed.toast.mockClear();
    await open(["*"]);
    await addSite().click();
    await page.getByRole("button", { name: "Use Left buttock" }).click();
    await page.getByRole("button", { name: "Save" }).click();

    await vi.waitFor(() => expect(needed.reads).toHaveBeenCalled());
    await expect.element(page.getByTestId("site-dialog")).not.toBeInTheDocument();
    expect(needed.toast).not.toHaveBeenCalled();
  });

  it("is not offered once it is recorded", async () => {
    needed.runs = [];
    await open(["*"]);
    expect(addSite().elements()).toHaveLength(0);
  });

  it("is not offered to a viewer who cannot write devices", async () => {
    await open(["devices.read"]);
    expect(addSite().elements()).toHaveLength(0);
  });
});

describe("TrackerPillBar", () => {
  it("shows a pill when the clock passes the time the server resolved", async () => {
    const instance = run(now + 2 * HOUR);
    const screen = await render(TrackerPillBar, {
      instances: [instance],
      definitions: [DEFINITION],
      now,
    });
    expect(pill().elements()).toHaveLength(0);

    await screen.rerender({
      instances: [instance],
      definitions: [DEFINITION],
      now: now + 2 * HOUR - 1,
    });
    expect(pill().elements()).toHaveLength(0);

    await screen.rerender({
      instances: [instance],
      definitions: [DEFINITION],
      now: now + 2 * HOUR,
    });
    await expect.element(pill()).toBeVisible();
  });

  it("never shows a pill for a tracker with no show time", async () => {
    const instance: TrackerInstanceDto = { ...run(now - HOUR), shownFrom: undefined };
    await render(TrackerPillBar, {
      instances: [instance],
      definitions: [DEFINITION],
      now: now + 100 * HOUR,
    });

    expect(pill().elements()).toHaveLength(0);
  });
});
