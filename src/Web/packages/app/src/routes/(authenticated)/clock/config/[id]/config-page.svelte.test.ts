import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage } from "vitest/browser";
import { page } from "$app/state";
import { resolveChartThresholds } from "@nocturne/charts/core";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { changeTabVisibility, setTabHidden } from "#lib/test-stubs/tab-visibility.js";

type Navigation = { type: string; to: { url: URL } | null; cancel: () => void };

const mocks = vi.hoisted(() => ({
  refreshFaces: vi.fn(),
  refreshPreview: vi.fn(),
  update: vi.fn(),
  copy: vi.fn(),
  toastSuccess: vi.fn(),
  toastError: vi.fn(),
  gotos: [] as unknown[],
  guards: [] as ((navigation: Navigation) => void)[],
}));

vi.mock("$app/navigation", async (original) => ({
  ...(await original<object>()),
  goto: (url: unknown) => {
    mocks.gotos.push(url);
    return Promise.resolve();
  },
  beforeNavigate: (guard: (navigation: Navigation) => void) => mocks.guards.push(guard),
}));
vi.mock("svelte-sonner", () => ({
  toast: { success: mocks.toastSuccess, error: mocks.toastError },
}));
vi.mock("#lib/hooks/copy-feedback.svelte.js", () => ({
  createCopyFeedback: () => ({ copy: mocks.copy, isCopied: () => false }),
}));
vi.mock("#lib/api/generated/trackers.generated.remote.js", () => ({
  getDefinitions: () => remoteQuery(() => []),
}));
vi.mock("#lib/api/clockfaces.remote.js", () => ({
  getByIdForEdit: () =>
    remoteQuery(() => ({
      name: "Bedside",
      config: {
        rows: [{ elements: [{ id: "iob-1", type: "iob" }, { id: "time-1", type: "time" }] }],
        settings: { timeFormat: "24" },
      },
    })),
}));
vi.mock("#lib/api/generated/clockFaces.generated.remote.js", () => ({
  list: () => Object.assign(remoteQuery(() => []), { refresh: mocks.refreshFaces }),
  getStarter: () => remoteQuery(() => ({ rows: [{ elements: [{ type: "sg", size: 40 }] }], settings: {} })),
  update: mocks.update,
}));
vi.mock("#lib/api/generated/clockFaceDatas.generated.remote.js", () => ({
  getClockFaceParts: () => remoteQuery(() => undefined),
  previewClockFaceData: () => Object.assign(remoteQuery(() => ({})), { refresh: mocks.refreshPreview }),
  previewClockFaceChart: () => remoteQuery(() => ({})),
}));
vi.mock("#lib/stores/realtime-store.svelte.js", async () => {
  const { getContext, setContext } = await import("svelte");
  return {
    getRealtimeStore: () => ({}),
    clockGlucoseSourceOf: () => ({
      currentBG: 120,
      bgDelta: 0,
      direction: "Flat",
      lastUpdated: Date.now(),
      demoMode: false,
      thresholds: resolveChartThresholds(),
    }),
    setClockGlucoseSource: (source: unknown) => setContext("clock-glucose", source),
    getClockGlucoseSource: () => getContext("clock-glucose"),
  };
});

import ConfigPage from "./+page.svelte";

async function renderLoaded() {
  const screen = render(ConfigPage);
  await expect.element(browserPage.getByPlaceholder("Clock name")).toHaveValue("Bedside");
  return screen;
}

/** Runs the page's latest navigation guard, as SvelteKit does before a navigation; true when it cancels it. */
function navigate(type: string, to: string | null): boolean {
  let cancelled = false;
  mocks.guards.at(-1)?.({
    type,
    to: to ? { url: new URL(to, window.location.href) } : null,
    cancel: () => (cancelled = true),
  });
  return cancelled;
}

const unsaved = () => browserPage.getByTestId("clock-unsaved");
const canvas = () => document.querySelector("[data-testid='clock-face-rows']");

async function resetToDefault() {
  const settings = document.querySelector(".lucide-settings")?.closest("button");
  (settings as HTMLButtonElement).click();
  await browserPage.getByRole("button", { name: "Reset to default" }).click();
  await expect.poll(() => canvas()?.textContent).toContain("120");
}

describe("clock builder page refreshing what a face shows", () => {
  beforeEach(() => {
    page.params = { id: "face-1" };
    mocks.refreshFaces.mockReset();
    mocks.refreshFaces.mockResolvedValue(undefined);
    mocks.refreshPreview.mockReset();
    mocks.refreshPreview.mockResolvedValue(undefined);
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    vi.setSystemTime(new Date(2026, 10, 30, 9, 59, 58));
  });

  afterEach(() => {
    vi.useRealTimers();
    setTabHidden(false);
  });

  it("reads the screen status and the preview data every minute while the tab is visible", async () => {
    await renderLoaded();

    await vi.advanceTimersByTimeAsync(59_000);
    expect(mocks.refreshFaces).not.toHaveBeenCalled();
    expect(mocks.refreshPreview).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1_000);

    expect(mocks.refreshFaces).toHaveBeenCalledOnce();
    expect(mocks.refreshPreview).toHaveBeenCalledOnce();
  });

  it("stops reading both while the tab is hidden, and reads both as soon as it is shown", async () => {
    await renderLoaded();

    changeTabVisibility(true);
    await vi.advanceTimersByTimeAsync(180_000);
    expect(mocks.refreshFaces).not.toHaveBeenCalled();
    expect(mocks.refreshPreview).not.toHaveBeenCalled();

    changeTabVisibility(false);
    expect(mocks.refreshFaces).toHaveBeenCalledOnce();
    expect(mocks.refreshPreview).toHaveBeenCalledOnce();
  });

  it("stops reading both once the page is gone", async () => {
    const screen = await renderLoaded();

    await screen.unmount();
    await vi.advanceTimersByTimeAsync(180_000);

    expect(mocks.refreshFaces).not.toHaveBeenCalled();
    expect(mocks.refreshPreview).not.toHaveBeenCalled();
  });

  it("moves the preview's clock on every second", async () => {
    await renderLoaded();
    await expect.element(browserPage.getByText("09:59")).toBeVisible();

    await vi.advanceTimersByTimeAsync(2_000);

    await expect.element(browserPage.getByText("10:00")).toBeVisible();
  });
});

describe("clock builder page keeping the edits", () => {
  beforeEach(() => {
    page.params = { id: "face-1" };
    mocks.update.mockReset();
    mocks.update.mockResolvedValue(undefined);
    mocks.copy.mockReset();
    mocks.copy.mockResolvedValue(true);
    mocks.toastSuccess.mockReset();
    mocks.toastError.mockReset();
    mocks.gotos.length = 0;
    mocks.guards.length = 0;
  });

  it("draws the canvas through the screen's renderer, dark in the light theme", async () => {
    document.documentElement.classList.remove("dark");
    await renderLoaded();

    const face = canvas()!.parentElement!;
    expect(face.classList.contains("dark")).toBe(true);
    // The renderer names an element that shows nothing only in the editor.
    expect(canvas()!.textContent).toContain("IOB");
    expect(getComputedStyle(face).backgroundColor).not.toBe(getComputedStyle(document.body).backgroundColor);
  });

  it("marks the face Unsaved while it has edits, and clears the mark on save", async () => {
    await renderLoaded();
    await expect.element(unsaved()).not.toBeInTheDocument();

    await browserPage.getByPlaceholder("Clock name").fill("Kitchen");
    await expect.element(unsaved()).toBeVisible();

    await browserPage.getByRole("button", { name: "Save", exact: true }).click();

    await expect.element(unsaved()).not.toBeInTheDocument();
    expect(mocks.update).toHaveBeenCalledWith(
      expect.objectContaining({ id: "face-1", request: expect.objectContaining({ name: "Kitchen" }) })
    );
  });

  it("asks before it leaves unsaved edits, and not after a save", async () => {
    await renderLoaded();
    expect(navigate("link", "/clock")).toBe(false);

    await browserPage.getByPlaceholder("Clock name").fill("Kitchen");
    await vi.waitFor(() => expect(navigate("leave", null)).toBe(true));
    expect(navigate("link", "/clock")).toBe(true);
    const dialog = browserPage.getByRole("alertdialog");
    await expect.element(dialog).toHaveTextContent("Your changes are not saved. You lose them when you leave.");
    await dialog.getByRole("button", { name: "Stay" }).click();
    expect(mocks.gotos).toEqual([]);

    expect(navigate("link", "/clock")).toBe(true);
    await browserPage.getByRole("alertdialog").getByRole("button", { name: "Leave" }).click();
    await vi.waitFor(() => expect(mocks.gotos).toHaveLength(1));
    expect(String(mocks.gotos[0])).toContain("/clock");

    await browserPage.getByRole("button", { name: "Save", exact: true }).click();
    await expect.element(unsaved()).not.toBeInTheDocument();
    expect(navigate("link", "/clock")).toBe(false);
  });

  it("resets to the default layout as an edit Undo takes back", async () => {
    await renderLoaded();
    expect(canvas()!.textContent).toContain("IOB");

    await resetToDefault();
    expect(canvas()!.textContent).not.toContain("IOB");
    await expect.element(unsaved()).toBeVisible();

    await browserPage.getByTitle(/^Undo/).click();

    await expect.poll(() => canvas()?.textContent).toContain("IOB");
    expect(canvas()!.textContent).not.toContain("120");
    await expect.element(unsaved()).not.toBeInTheDocument();
  });

  it("copies the link of a face with no edits without saving it", async () => {
    await renderLoaded();

    await browserPage.getByRole("button", { name: "Copy link" }).click();

    await vi.waitFor(() => expect(mocks.copy).toHaveBeenCalledWith(`${window.location.origin}/clock/face-1`));
    expect(mocks.update).not.toHaveBeenCalled();
  });

  it("saves the edits before it copies the link", async () => {
    await renderLoaded();
    await browserPage.getByPlaceholder("Clock name").fill("Kitchen");
    let savedWhenCopied = false;
    mocks.copy.mockImplementation(async () => {
      savedWhenCopied = mocks.update.mock.calls.length === 1;
      return true;
    });

    await browserPage.getByRole("button", { name: "Save and copy link" }).click();

    await vi.waitFor(() => expect(mocks.copy).toHaveBeenCalledOnce());
    expect(savedWhenCopied).toBe(true);
    expect(mocks.update).toHaveBeenCalledWith(
      expect.objectContaining({ request: expect.objectContaining({ name: "Kitchen" }) })
    );
    await expect.element(unsaved()).not.toBeInTheDocument();
  });

  it("does not copy the link when the save fails, and says why", async () => {
    await renderLoaded();
    await browserPage.getByPlaceholder("Clock name").fill("Kitchen");
    mocks.update.mockRejectedValue(
      Object.assign(new Error("Bad Request"), { status: 400, body: { message: "rows: a face holds at most 50 rows" } })
    );

    await browserPage.getByRole("button", { name: "Save and copy link" }).click();

    await vi.waitFor(() => expect(mocks.toastError).toHaveBeenCalledOnce());
    expect(mocks.toastError).toHaveBeenCalledWith("Link not copied", {
      description: expect.stringMatching(/\S/),
    });
    expect(mocks.copy).not.toHaveBeenCalled();
    await expect.element(unsaved()).toBeVisible();
  });

  it("previews the edits not yet saved, full screen", async () => {
    await renderLoaded();
    await resetToDefault();

    await browserPage.getByRole("button", { name: "Preview" }).click();

    const preview = browserPage.getByRole("dialog", { name: "Preview" });
    await expect.element(preview).toBeVisible();
    await expect.element(preview).toHaveTextContent(/120/);
    expect(mocks.gotos).toEqual([]);
    expect(mocks.update).not.toHaveBeenCalled();
  });
});
