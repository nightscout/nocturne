import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page as browserPage, userEvent } from "vitest/browser";
import { page } from "$app/state";
import { pendingQuery, remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";
import { changeTabVisibility, setTabHidden } from "#lib/test-stubs/tab-visibility.js";
import { dragOver, startDrag } from "#lib/test-utils/drag.js";
import { markedBy } from "#lib/test-utils/forced-colors.js";

type Navigation = { type: string; to: { url: URL } | null; cancel: () => void };

const BEDSIDE = {
  name: "Bedside",
  config: {
    rows: [
      {
        elements: [
          { id: "iob-1", type: "iob" },
          { id: "time-1", type: "time" },
        ],
      },
    ],
    settings: { timeFormat: "24" },
  },
};

const mocks = vi.hoisted(() => ({
  face: null as unknown,
  refreshFaces: vi.fn(),
  refreshPreview: vi.fn(),
  update: vi.fn(),
  copyDeferred: vi.fn(),
  toastSuccess: vi.fn(),
  toastError: vi.fn(),
  parts: undefined as unknown,
  options: null as null | (() => unknown),
  gotos: [] as unknown[],
  guards: [] as ((navigation: Navigation) => void)[],
}));

vi.mock("$app/navigation", async (importOriginal) => ({
  ...(await importOriginal<typeof import("$app/navigation")>()),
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
  createCopyFeedback: () => ({
    copy: vi.fn(),
    copyDeferred: mocks.copyDeferred,
    isCopied: () => false,
  }),
}));
vi.mock("#lib/api/generated/trackers.generated.remote.js", () => ({
  getDefinitions: () => remoteQuery(() => []),
}));
vi.mock("#lib/api/clockfaces.remote.js", () => ({
  getByIdForEdit: () => remoteQuery(() => mocks.face ?? BEDSIDE),
}));
vi.mock("#lib/api/generated/clockFaces.generated.remote.js", () => ({
  list: () => remoteQuery(() => [], { refresh: mocks.refreshFaces }),
  getStarter: () =>
    remoteQuery(() => ({ rows: [{ elements: [{ type: "sg", size: 40 }] }], settings: {} })),
  update: mocks.update,
}));
vi.mock("#lib/api/generated/clockFaceDatas.generated.remote.js", () => ({
  getClockFaceParts: () => remoteQuery(() => mocks.parts),
  previewClockFaceData: () => remoteQuery(() => ({}), { refresh: mocks.refreshPreview }),
  previewClockFaceChart: () => remoteQuery(() => ({})),
}));
vi.mock("#lib/api/generated/metadatas.generated.remote.js", async () => {
  const { servedChartOptions } = await import("#lib/test-fixtures/served-chart-options.js");
  return {
    getChartOptions: () => (mocks.options?.() ?? remoteQuery(() => servedChartOptions)) as never,
  };
});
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
    }),
    setClockGlucoseSource: (source: unknown) => setContext("clock-glucose", source),
    getClockGlucoseSource: () => getContext("clock-glucose"),
  };
});

import ConfigPage from "./+page.svelte";

async function renderLoaded() {
  const screen = await render(ConfigPage);
  await expect.element(browserPage.getByPlaceholder("Clock name")).toHaveValue("Bedside");
  return screen;
}

/**
 * Runs the page's latest navigation guard, as SvelteKit does before a navigation; true when it
 * cancels it.
 */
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
    mocks.face = null;
    mocks.update.mockReset();
    mocks.update.mockResolvedValue(undefined);
    mocks.copyDeferred.mockReset();
    // As the clipboard does: the write lands once the text comes, and nothing is copied if it fails.
    mocks.copyDeferred.mockImplementation((text: Promise<string>) =>
      text.then(
        () => true,
        () => false
      )
    );
    mocks.toastSuccess.mockReset();
    mocks.toastError.mockReset();
    mocks.gotos.length = 0;
    mocks.guards.length = 0;
    mocks.parts = undefined;
    mocks.options = null;
  });

  it("draws the canvas through the screen's renderer, dark in the light theme", async () => {
    document.documentElement.classList.remove("dark");
    await renderLoaded();

    const face = canvas()!.parentElement!;
    expect(face.classList.contains("dark")).toBe(true);
    // The renderer names an element that shows nothing only in the editor.
    expect(canvas()!.textContent).toContain("IOB");
    expect(getComputedStyle(face).backgroundColor).not.toBe(
      getComputedStyle(document.body).backgroundColor
    );
  });

  it("scrolls the canvas to a row wider than it, rather than clipping the row", async () => {
    const words = ["First", "Second", "Third", "Last"];
    mocks.face = {
      name: "Bedside",
      config: { rows: [{ elements: words.map((text) => ({ type: "text", text, size: 160 })) }] },
    };
    await renderLoaded();

    const face = canvas()!.parentElement!;
    const scroller = face.parentElement!;
    expect(scroller.scrollWidth).toBeGreaterThan(scroller.clientWidth);

    const first = browserPage.getByText("First", { exact: true }).element();
    expect(first.getBoundingClientRect().left).toBeGreaterThanOrEqual(
      scroller.getBoundingClientRect().left
    );

    const last = browserPage.getByText("Last", { exact: true }).element();
    last.scrollIntoView({ inline: "end" });
    await expect.poll(() => scroller.scrollLeft).toBeGreaterThan(0);
    expect(last.getBoundingClientRect().right).toBeLessThanOrEqual(
      scroller.getBoundingClientRect().right + 1
    );
  });

  describe("with the keyboard", () => {
    const onCanvas = () =>
      [...canvas()!.querySelectorAll('[role="group"]')].map((row) =>
        [...row.querySelectorAll("button[data-element-id]")].map((b) =>
          b.getAttribute("aria-label")
        )
      );
    const element = (text: string) =>
      browserPage.getByRole("button", { name: `Text: ${text}`, exact: true });

    beforeEach(async () => {
      mocks.parts = [];
      mocks.face = {
        name: "Bedside",
        config: {
          rows: [
            { elements: ["A", "B"].map((text) => ({ type: "text", text })) },
            { elements: [{ type: "text", text: "C" }] },
          ],
        },
      };
      await renderLoaded();
    });

    it("moves the selected element with the arrow keys, and the focus goes with it", async () => {
      await element("A").click();
      await userEvent.keyboard("{ArrowRight}");
      await expect.poll(onCanvas).toEqual([["Text: B", "Text: A"], ["Text: C"]]);
      await expect.element(element("A")).toHaveFocus();
      await expect.element(browserPage.getByText("Row 1, position 2.")).toBeInTheDocument();

      await userEvent.keyboard("{ArrowDown}");
      await expect.poll(onCanvas).toEqual([["Text: B"], ["Text: C", "Text: A"]]);
      await expect.element(element("A")).toHaveFocus();

      await userEvent.keyboard("{ArrowDown}");
      await expect.poll(onCanvas).toEqual([["Text: B"], ["Text: C"], ["Text: A"]]);
      await expect.element(element("A")).toHaveFocus();
    });

    it.each(["Delete", "Backspace"])("removes the selected element with %s", async (key) => {
      await element("A").click();
      await userEvent.keyboard(`{${key}}`);

      await expect.poll(onCanvas).toEqual([["Text: B"], ["Text: C"]]);
      await expect.element(element("B")).toHaveFocus();
    });

    it("moves and removes an element that was just added, with no click on it", async () => {
      await browserPage.getByRole("button", { name: "Add an element to the last row" }).click();
      await browserPage.getByRole("button", { name: "Time", exact: true }).click();
      await expect.poll(onCanvas).toEqual([
        ["Text: A", "Text: B"],
        ["Text: C", "Time"],
      ]);
      const time = browserPage.getByRole("button", { name: "Time", exact: true });
      await expect.element(time).toHaveFocus();

      await userEvent.keyboard("{ArrowLeft}");
      await expect.poll(onCanvas).toEqual([
        ["Text: A", "Text: B"],
        ["Time", "Text: C"],
      ]);
      await userEvent.keyboard("{Delete}");
      await expect.poll(onCanvas).toEqual([["Text: A", "Text: B"], ["Text: C"]]);
    });

    it("leaves an element that has the focus but is not selected", async () => {
      await element("A").click();
      (element("B").element() as HTMLElement).focus();
      await userEvent.keyboard("{ArrowLeft}{Delete}");

      expect(onCanvas()).toEqual([["Text: A", "Text: B"], ["Text: C"]]);
    });
  });

  it("does not save an image address that is not https, and opens the field that holds it", async () => {
    mocks.face = {
      name: "Bedside",
      config: { rows: [], settings: { backgroundImage: "http://images.example/a.png" } },
    };
    await renderLoaded();

    await browserPage.getByRole("button", { name: "Save", exact: true }).click();

    await expect
      .element(browserPage.getByRole("textbox", { name: "Background image address" }))
      .toBeVisible();
    expect(mocks.update).not.toHaveBeenCalled();
  });

  async function openAddMenu() {
    const trigger = document.querySelector(".lucide-plus")?.closest("button");
    (trigger as HTMLButtonElement).click();
    await expect.element(browserPage.getByText("Add element")).toBeVisible();
  }

  it("disables adding a chart, with the reason, until the chart settings are read", async () => {
    mocks.parts = [];
    mocks.options = () => pendingQuery();
    await renderLoaded();
    await openAddMenu();

    await expect.element(browserPage.getByRole("button", { name: "Chart" })).toBeDisabled();
    await expect.element(browserPage.getByText("The chart settings are loading.")).toBeVisible();
  });

  it("says the chart settings could not be loaded when the read failed", async () => {
    mocks.parts = [];
    mocks.options = () => remoteQueryError(new Error("boom"));
    await renderLoaded();
    await openAddMenu();

    await expect.element(browserPage.getByRole("button", { name: "Chart" })).toBeDisabled();
    await expect
      .element(browserPage.getByText("The chart settings could not be loaded."))
      .toBeVisible();
  });

  it("adds a chart without the tracks its editor may not add", async () => {
    mocks.parts = [{ type: "chart", feature: "showBolus", missingScope: "treatments.read" }];
    await renderLoaded();
    await openAddMenu();

    await browserPage.getByRole("button", { name: "Chart" }).click();
    await browserPage.getByRole("button", { name: "Save", exact: true }).click();

    const request = mocks.update.mock.calls.at(-1)?.[0].request;
    const chart = request.config.rows
      .flatMap((row: { elements: { type: string }[] }) => row.elements)
      .find((element: { type: string }) => element.type === "chart");
    expect(chart.chartConfig).toEqual(expect.objectContaining({ showBolus: false }));
    expect(chart.chartConfig.showCarbs).not.toBe(false);
  });

  it("marks the face Unsaved while it has edits, and clears the mark on save", async () => {
    await renderLoaded();
    await expect.element(unsaved()).not.toBeInTheDocument();

    await browserPage.getByPlaceholder("Clock name").fill("Kitchen");
    await expect.element(unsaved()).toBeVisible();

    await browserPage.getByRole("button", { name: "Save", exact: true }).click();

    await expect.element(unsaved()).not.toBeInTheDocument();
    expect(mocks.update).toHaveBeenCalledWith(
      expect.objectContaining({
        id: "face-1",
        request: expect.objectContaining({ name: "Kitchen" }),
      })
    );
  });

  it("asks before it leaves unsaved edits, and not after a save", async () => {
    await renderLoaded();
    expect(navigate("link", "/clock")).toBe(false);

    await browserPage.getByPlaceholder("Clock name").fill("Kitchen");
    await vi.waitFor(() => expect(navigate("leave", null)).toBe(true));
    expect(navigate("link", "/clock")).toBe(true);
    const dialog = browserPage.getByRole("alertdialog");
    await expect
      .element(dialog)
      .toMatchTextContent("Your changes are not saved. You lose them when you leave.");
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

  /** The text the latest copy was given, settled: the link, or the reason nothing was copied. */
  async function copiedText() {
    const text = mocks.copyDeferred.mock.calls.at(-1)?.[0] as Promise<string>;
    return text.then(
      (link) => ({ link }),
      (error: Error) => ({ error: error.message })
    );
  }

  it("copies the link of a face with no edits without saving it", async () => {
    await renderLoaded();

    await browserPage.getByRole("button", { name: "Copy link" }).click();

    await vi.waitFor(() => expect(mocks.copyDeferred).toHaveBeenCalledOnce());
    expect(await copiedText()).toEqual({ link: `${window.location.origin}/clock/face-1` });
    expect(mocks.update).not.toHaveBeenCalled();
    await vi.waitFor(() => expect(mocks.toastSuccess).toHaveBeenCalledOnce());
  });

  it("starts the copy in the click and gives it the link once the edits are saved", async () => {
    await renderLoaded();
    await browserPage.getByPlaceholder("Clock name").fill("Kitchen");
    let finishSave!: () => void;
    mocks.update.mockReturnValue(new Promise<void>((resolve) => (finishSave = resolve)));

    await browserPage.getByRole("button", { name: "Save and copy link" }).click();

    // Started while the save is still running, so the click's permission to copy still holds.
    await vi.waitFor(() => expect(mocks.copyDeferred).toHaveBeenCalledOnce());
    expect(mocks.update).toHaveBeenCalledWith(
      expect.objectContaining({ request: expect.objectContaining({ name: "Kitchen" }) })
    );
    expect(mocks.toastSuccess).not.toHaveBeenCalled();
    finishSave();

    expect(await copiedText()).toEqual({ link: `${window.location.origin}/clock/face-1` });
    await vi.waitFor(() => expect(mocks.toastSuccess).toHaveBeenCalledOnce());
    await expect.element(unsaved()).not.toBeInTheDocument();
  });

  it("copies nothing when the save fails, and says why", async () => {
    await renderLoaded();
    await browserPage.getByPlaceholder("Clock name").fill("Kitchen");
    mocks.update.mockRejectedValue(
      Object.assign(new Error("Bad Request"), {
        status: 400,
        body: { message: "rows: a face holds at most 50 rows" },
      })
    );

    await browserPage.getByRole("button", { name: "Save and copy link" }).click();

    await vi.waitFor(() => expect(mocks.toastError).toHaveBeenCalledOnce());
    expect(mocks.toastError).toHaveBeenCalledWith("Link not copied", {
      description: expect.stringMatching(/\S/),
    });
    expect(await copiedText()).toEqual({ error: expect.any(String) });
    expect(mocks.toastSuccess).not.toHaveBeenCalled();
    await expect.element(unsaved()).toBeVisible();
  });

  it("shows the link to copy by hand when the browser refuses to copy it", async () => {
    await renderLoaded();
    await browserPage.getByPlaceholder("Clock name").fill("Kitchen");
    mocks.copyDeferred.mockImplementation((text: Promise<string>) => text.then(() => false));

    const status = browserPage.getByTestId("clock-link-status");
    const region = status.element();
    expect(region.getAttribute("role")).toBe("status");
    expect(region.textContent?.trim()).toBe("");

    await browserPage.getByRole("button", { name: "Save and copy link" }).click();

    const field = browserPage.getByLabelText("Clock link");
    await expect.element(field).toHaveValue(`${window.location.origin}/clock/face-1`);
    await expect.element(field).toHaveFocus();
    expect(mocks.update).toHaveBeenCalledOnce();
    expect(mocks.toastSuccess).not.toHaveBeenCalledWith(expect.stringContaining("Link copied"));

    // The message fills a live region that was there before it, and holds the message only.
    await expect
      .element(status)
      .toMatchTextContent("The browser did not copy the link. Copy it from here:");
    expect(status.element().contains(field.element())).toBe(false);

    await browserPage.getByRole("button", { name: "Close" }).click();
    await expect.element(field).not.toBeInTheDocument();
    await expect.element(status).toMatchTextContent("");
    expect(status.element()).toBe(region);
  });

  it("opens the setup sheet for a face with no edits without saving it", async () => {
    await renderLoaded();

    await browserPage.getByRole("button", { name: "Set up a screen" }).click();

    const sheet = browserPage.getByRole("dialog", { name: "Set up a screen" });
    await expect.element(sheet).toBeVisible();
    await expect
      .element(sheet.getByRole("textbox", { name: "Clock link" }))
      .toHaveValue(`${page.url.origin}/clock/face-1`);
    expect(mocks.update).not.toHaveBeenCalled();
  });

  it("saves the edits before it opens the setup sheet, since the device shows the saved face", async () => {
    await renderLoaded();
    await browserPage.getByPlaceholder("Clock name").fill("Kitchen");
    mocks.update.mockResolvedValue(undefined);

    await browserPage.getByRole("button", { name: "Save and set up a screen" }).click();

    await expect
      .element(browserPage.getByRole("dialog", { name: "Set up a screen" }))
      .toBeVisible();
    expect(mocks.update).toHaveBeenCalledWith(
      expect.objectContaining({ request: expect.objectContaining({ name: "Kitchen" }) })
    );
    await expect.element(unsaved()).not.toBeInTheDocument();
  });

  it("does not open the setup sheet when the save fails, and says why", async () => {
    await renderLoaded();
    await browserPage.getByPlaceholder("Clock name").fill("Kitchen");
    mocks.update.mockRejectedValue(new Error("Bad Request"));

    await browserPage.getByRole("button", { name: "Save and set up a screen" }).click();

    await vi.waitFor(() =>
      expect(mocks.toastError).toHaveBeenCalledWith("The screen setup did not open", {
        description: expect.stringMatching(/\S/),
      })
    );
    expect(browserPage.getByRole("dialog", { name: "Set up a screen" }).query()).toBeNull();
  });

  it("previews the edits not yet saved, full screen", async () => {
    await renderLoaded();
    await resetToDefault();

    await browserPage.getByRole("button", { name: "Preview" }).click();

    const preview = browserPage.getByRole("dialog", { name: "Preview" });
    await expect.element(preview).toBeVisible();
    await expect.element(preview).toMatchTextContent(/120/);
    expect(mocks.gotos).toEqual([]);
    expect(mocks.update).not.toHaveBeenCalled();
  });

  it("marks the row a dragged element lands on, with forced colors", async () => {
    await renderLoaded();
    const row = browserPage.getByRole("group", { name: "Row 1" });
    await expect.element(row).toBeVisible();
    const element = canvas()!.querySelector("[draggable=true]")!;

    await startDrag(element);
    expect(await markedBy(row.element(), () => dragOver(row.element()))).toBeGreaterThan(1);
  });
});
