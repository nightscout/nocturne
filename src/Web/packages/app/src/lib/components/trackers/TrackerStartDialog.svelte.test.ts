import { page } from "vitest/browser";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { BodySite, SitePlacementKind, TrackerCategory, TrackerMode } from "#lib/api/index.js";
import { SITE_MAP } from "#lib/components/sites/site-fixtures.js";
import { renderDialog } from "#lib/test-utils/overlay-focus.js";
import TrackerStartDialog from "./TrackerStartDialog.svelte";

const calls = vi.hoisted(() => ({
  start: vi.fn(async (_request: unknown) => ({ id: "run" })),
  create: vi.fn(async (_request: unknown) => ({})),
  error: vi.fn(),
  viewer: { effectivePermissions: ["devices.readwrite"] },
}));
vi.mock("$app/state", () => ({ page: { data: calls.viewer, url: new URL("http://localhost/") } }));
vi.mock("svelte-sonner", () => ({ toast: { error: calls.error, success: vi.fn() } }));
vi.mock("#lib/api/generated/trackers.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getReplacement: () => remoteQuery(() => ({})),
    startInstance: remoteCommand(calls.start),
  };
});
vi.mock("#lib/api/generated/sitePlacements.generated.remote.js", async () => {
  const { remoteCommand, remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getSitePlacements: () => remoteQuery(() => ({ data: [] })),
    createSitePlacement: remoteCommand(calls.create),
  };
});
vi.mock("#lib/api/generated/siteRotations.generated.remote.js", async () => {
  const { remoteQuery } = await import("#lib/test-stubs/remote-resource.js");
  return {
    getSiteZones: () => remoteQuery(() => SITE_MAP),
    getRunsWithoutSite: () => remoteQuery(() => []),
    getSiteRotationSettings: () =>
      remoteQuery(() => ({
        kinds: [
          {
            kind: SitePlacementKind.InfusionSite,
            enabled: true,
            trackerCategories: [TrackerCategory.Cannula],
          },
        ],
      })),
  };
});

const startDialog = async (category = TrackerCategory.Cannula) => {
  const onStart = vi.fn();
  await renderDialog(TrackerStartDialog, {
    open: true,
    definition: { id: "definition", name: "Set", category, mode: TrackerMode.Duration },
    onClose: () => {},
    onStart,
  });
  return onStart;
};
const start = () => page.getByRole("button", { name: "Start", exact: true });
const suggested = () => page.getByRole("button", { name: "Use Left buttock" });

describe("the place on the body in TrackerStartDialog", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    calls.viewer.effectivePermissions = ["devices.readwrite"];
  });

  it("is saved for the run that started", async () => {
    const onStart = await startDialog();
    await suggested().click();
    await start().click();

    await vi.waitFor(() => expect(onStart).toHaveBeenCalledOnce());
    expect(calls.create).toHaveBeenCalledWith(
      expect.objectContaining({
        kind: SitePlacementKind.InfusionSite,
        zone: BodySite.BackLeftButtock,
        trackerInstanceId: "run",
      })
    );
  });

  it("is optional", async () => {
    const onStart = await startDialog();
    await expect.element(suggested()).toBeVisible();
    await start().click();
    await vi.waitFor(() => expect(onStart).toHaveBeenCalledOnce());
    expect(calls.create).not.toHaveBeenCalled();
  });

  it("leaves the run started, and says so, when it is not saved", async () => {
    calls.create.mockRejectedValueOnce(new Error("no"));
    const onStart = await startDialog();
    await suggested().click();
    await start().click();

    await vi.waitFor(() => expect(onStart).toHaveBeenCalledOnce());
    expect(calls.start).toHaveBeenCalledOnce();
    expect(calls.error).toHaveBeenCalledWith(expect.stringContaining("the place was not saved"));
  });

  it.each([
    ["a tracker that follows no site", TrackerCategory.Reservoir, ["devices.readwrite"]],
    ["a viewer who cannot write devices", TrackerCategory.Cannula, ["devices.read"]],
  ])("is not asked for %s", async (_, category, permissions) => {
    calls.viewer.effectivePermissions = permissions;
    await startDialog(category);
    await expect.element(start()).toBeVisible();
    await expect.element(suggested()).not.toBeInTheDocument();
  });
});
