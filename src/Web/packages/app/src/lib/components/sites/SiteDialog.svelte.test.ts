import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { BodySite, DeviceCategory, SitePlacementKind, type SitePlacement } from "#lib/api/index.js";
import {
  createSitePlacement,
  getSitePlacements,
} from "#lib/api/generated/sitePlacements.generated.remote.js";
import { updatedBy } from "#lib/test-stubs/remote-resource.js";
import { renderDialog } from "#lib/test-utils/overlay-focus.js";
import SiteDialog from "./SiteDialog.svelte";
import { SITE_MAP } from "./site-fixtures";
import { clockInputValue } from "#lib/utils/clock-input.js";

const calls = vi.hoisted(() => ({
  create: vi.fn(async (_request: unknown) => ({})),
  update: vi.fn(async (_request: unknown) => ({})),
}));
vi.mock("#lib/api/generated/sitePlacements.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getSitePlacements: () => remoteQuery(() => ({ data: [] })),
    createSitePlacement: remoteCommand(calls.create),
    updateSitePlacement: remoteCommand(calls.update),
  };
});
vi.mock("#lib/api/generated/siteRotations.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getSiteZones: () => remoteQuery(() => SITE_MAP),
    getRunsWithoutSite: () => remoteQuery(() => []),
  };
});
vi.mock("#lib/api/generated/patientRecords.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getDevices: () =>
      remoteQuery(() => [
        { id: "pump", isCurrent: true, deviceCategory: DeviceCategory.InsulinPump, model: "Pump" },
        { id: "cgm", isCurrent: true, deviceCategory: DeviceCategory.CGM, model: "Sensor" },
      ]),
  };
});

const save = () => page.getByRole("button", { name: "Save" });
const stored: SitePlacement = {
  id: "site",
  kind: SitePlacementKind.InfusionSite,
  bodySite: BodySite.FrontLeftLowerAbdomen,
  timestamp: "2026-12-20T07:31:45.000Z",
  removedAt: "2026-12-22T21:05:12.000Z",
};

describe("SiteDialog", () => {
  beforeEach(() => {
    calls.create.mockClear();
    calls.update.mockClear();
  });

  it("records a new site with the place that is selected", async () => {
    const onClose = vi.fn();
    await renderDialog(SiteDialog, { kind: SitePlacementKind.InfusionSite, onClose });
    await expect.element(save()).toBeDisabled();
    await page.getByRole("button", { name: "Use Left buttock" }).click();
    await save().click();

    await vi.waitFor(() => expect(onClose).toHaveBeenCalledOnce());
    expect(calls.create).toHaveBeenCalledWith(
      expect.objectContaining({
        kind: SitePlacementKind.InfusionSite,
        zone: BodySite.BackLeftButtock,
        placedAt: expect.any(String),
      })
    );
    expect(updatedBy(createSitePlacement).at(-1), "the history is read again").toEqual([
      getSitePlacements,
    ]);
  });

  it("offers only the devices that such a site can belong to", async () => {
    await renderDialog(SiteDialog, { kind: SitePlacementKind.InfusionSite, onClose: () => {} });
    await page.getByLabelText("Device (optional)").click();
    await expect.element(page.getByRole("option", { name: "Pump" })).toBeVisible();
    expect(page.getByRole("option", { name: "Sensor" }).elements()).toHaveLength(0);
  });

  it("gives the site of a tracker its run, and leaves its time to the server", async () => {
    await renderDialog(SiteDialog, {
      kind: SitePlacementKind.InfusionSite,
      trackerInstanceId: "run",
      onClose: () => {},
    });
    expect(page.getByLabelText("Placed").elements()).toHaveLength(0);
    await page.getByRole("button", { name: "Use Left buttock" }).click();
    await save().click();
    await vi.waitFor(() =>
      expect(calls.create).toHaveBeenCalledWith(
        expect.objectContaining({ trackerInstanceId: "run", placedAt: undefined })
      )
    );
  });

  it("sends the stored times with their seconds when only the note changes", async () => {
    await renderDialog(SiteDialog, {
      kind: SitePlacementKind.InfusionSite,
      placement: stored,
      onClose: () => {},
    });
    await page.getByLabelText("Notes (optional)").fill("sore");
    await save().click();
    await vi.waitFor(() =>
      expect(calls.update).toHaveBeenCalledWith({
        id: "site",
        request: expect.objectContaining({
          zone: BodySite.FrontLeftLowerAbdomen,
          placedAt: stored.timestamp,
          removedAt: stored.removedAt,
          notes: "sore",
        }),
      })
    );
  });

  it("sends no end when the field is cleared, and refuses one before the start", async () => {
    await renderDialog(SiteDialog, {
      kind: SitePlacementKind.InfusionSite,
      placement: stored,
      onClose: () => {},
    });
    const removed = page.getByLabelText("Removed (optional)");
    await removed.fill(clockInputValue(Date.parse("2026-12-19T07:00:00.000Z")));
    await expect.element(page.getByRole("alert")).toBeVisible();
    await expect.element(save()).toBeDisabled();
    await removed.fill("");
    await save().click();
    await vi.waitFor(() =>
      expect(calls.update).toHaveBeenCalledWith({
        id: "site",
        request: expect.objectContaining({ removedAt: undefined }),
      })
    );
  });
});
