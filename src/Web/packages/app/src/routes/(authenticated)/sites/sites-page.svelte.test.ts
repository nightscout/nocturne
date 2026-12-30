import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { page as pageState } from "$app/state";
import { BodySite, SiteArrow, SitePlacementKind, type SitePlacement } from "#lib/api/index.js";
import {
  deleteSitePlacement,
  getSitePlacements,
} from "#lib/api/generated/sitePlacements.generated.remote.js";
import { updatedBy } from "#lib/test-stubs/remote-resource.js";
import SitesPage from "./+page.svelte";

const served = vi.hoisted(() => ({ sites: [] as unknown[], total: 0 }));
const remove = vi.hoisted(() => vi.fn(async (_id: unknown) => ({})));
const saveSettings = vi.hoisted(() => vi.fn(async (_request: unknown) => ({})));
vi.mock("#lib/api/generated/sitePlacements.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getSitePlacements: () =>
      remoteQuery(() => ({ data: served.sites, pagination: { total: served.total } })),
    deleteSitePlacement: remoteCommand(remove),
  };
});
vi.mock("#lib/api/generated/siteRotations.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  const { SITE_MAP, SITE_SETTINGS } = await import("#lib/components/sites/site-fixtures.js");
  return {
    getSiteZones: () => remoteQuery(() => SITE_MAP),
    getRunsWithoutSite: () => remoteQuery(() => []),
    getSiteRotationSettings: () => remoteQuery(() => SITE_SETTINGS),
    saveSiteRotationSettings: remoteCommand(saveSettings),
  };
});

const worn: SitePlacement = {
  id: "worn",
  kind: SitePlacementKind.InfusionSite,
  bodySite: BodySite.FrontLeftLowerAbdomen,
  timestamp: "2026-12-22T21:00:00Z",
};
const ended: SitePlacement = {
  ...worn,
  id: "ended",
  bodySite: BodySite.Other,
  rawBodySite: "Left Earlobe",
  removedAt: "2026-12-22T21:00:00Z",
  notes: "sore",
};

const open = async (permissions = ["*"]) => {
  pageState.data = { effectivePermissions: permissions };
  await render(SitesPage);
  await expect.element(page.getByTestId("body-map")).toBeVisible();
};

describe("the page of body sites", () => {
  beforeEach(() => {
    served.sites = [worn, ended];
    served.total = 2;
    remove.mockClear();
    saveSettings.mockClear();
  });

  it("lists each site, with the name an app gave a place the map does not have", async () => {
    await open();
    const history = page.getByTestId("site-history");
    await expect.element(history.getByText("Left lower abdomen, front")).toBeVisible();
    await expect.element(history.getByText("In use")).toBeVisible();
    await expect.element(history.getByText("Left Earlobe")).toBeVisible();
    await expect.element(history.getByText("sore")).toBeVisible();
  });

  it("deletes a site only after a confirmation, and reads the history again", async () => {
    await open();
    await page.getByRole("button", { name: "Delete Left Earlobe" }).click();
    expect(remove).not.toHaveBeenCalled();
    await page.getByRole("alertdialog").getByRole("button", { name: "Delete" }).click();
    await vi.waitFor(() => expect(remove).toHaveBeenCalledWith("ended"));
    expect(updatedBy(deleteSitePlacement).at(-1)).toEqual([getSitePlacements]);
  });

  it("offers more only while there are more", async () => {
    await open();
    expect(page.getByRole("button", { name: "Show more" }).elements()).toHaveLength(0);
  });

  it("offers no change to a viewer who can only read", async () => {
    await open(["devices.read"]);
    await expect.element(page.getByTestId("site-history")).toBeVisible();
    expect(page.getByRole("button", { name: "Add body site" }).elements()).toHaveLength(0);
    expect(page.getByRole("button", { name: /^Edit/ }).elements()).toHaveLength(0);
    expect(page.getByTestId("site-settings").elements()).toHaveLength(0);
  });

  it.each([
    { permissions: ["devices.read"], tabs: 0 },
    { permissions: ["devices.read", "treatments.read"], tabs: 1 },
  ])("offers injections to a viewer with $permissions: $tabs", async ({ permissions, tabs }) => {
    await open(permissions);
    await expect.element(page.getByRole("tab", { name: "Sensor" })).toBeVisible();
    expect(page.getByRole("tab", { name: "Injection" }).elements()).toHaveLength(tabs);
  });

  it("shows the arrow of a site and says what an arrow can be", async () => {
    served.sites = [{ ...worn, arrow: SiteArrow.UpLeft }];
    await open();
    await expect.element(page.getByText("Arrow: Up and left")).toBeVisible();
    await expect.element(page.getByText(/place within the zone, or the way/)).toBeVisible();
  });

  it("saves the settings, and refuses a rest that is not a day count", async () => {
    await open();
    const card = page.getByTestId("site-settings");
    const save = card.getByRole("button", { name: "Save" });
    await expect.element(save).toBeDisabled();
    await card.getByLabelText("Rest in days").first().fill("400");
    await expect.element(card.getByRole("alert")).toBeVisible();
    await expect.element(save).toBeDisabled();
    await card.getByLabelText("Rest in days").first().fill("7");
    await card.getByRole("switch", { name: "Sensor" }).click();
    await save.click();
    await vi.waitFor(() =>
      expect(saveSettings).toHaveBeenCalledWith({
        kinds: [
          { kind: SitePlacementKind.InfusionSite, enabled: true, restDays: 7 },
          { kind: SitePlacementKind.Sensor, enabled: true, restDays: 14 },
          { kind: SitePlacementKind.Injection, enabled: true, restDays: 28 },
        ],
      })
    );
  });
});
