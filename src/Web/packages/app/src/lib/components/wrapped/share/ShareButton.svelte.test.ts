import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { WrappedSlideKind, WrappedUnit, type WrappedSlide, type WrappedStory } from "@nocturne/api-client";
import type { SlideEntry } from "../engine/story.js";

const drawn = vi.hoisted(() => ({
  render: vi.fn(),
  toastSuccess: vi.fn(),
  toastError: vi.fn(),
}));

vi.mock("./share-card.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("./share-card.js")>()),
  renderShareCard: (...args: unknown[]) => drawn.render(...args),
}));

vi.mock("svelte-sonner", () => ({ toast: { success: drawn.toastSuccess, error: drawn.toastError } }));

import ShareButton from "./ShareButton.svelte";

const story: WrappedStory = {
  year: 2026,
  final: false,
  unit: WrappedUnit.Mmol,
  hour12: false,
  rangeLowMgdl: 70,
  rangeHighMgdl: 180,
  days: [],
  slides: [],
};

const entryOf = (slide: WrappedSlide): SlideEntry<WrappedSlide> => ({ type: "slide", chapter: "Numbers", seconds: 7, slide });
const kit = entryOf({ kind: WrappedSlideKind.Kit, seconds: 7, kit: { sensors: 36, sites: 120 } } as WrappedSlide);

const card = () => ({
  file: new File([new Uint8Array([1, 2, 3])], "nocturne-2026-Kit.png", { type: "image/png" }),
  text: "Your 2026. You changed 36 sensors and 120 sites.",
});

const trigger = () => page.getByRole("button", { name: "Share this slide" });
const dialog = () => page.getByRole("dialog");

/** Gives the browser's navigator these members until the returned undo runs. */
function stubNavigator(stubs: Partial<Pick<Navigator, "canShare" | "share">>) {
  for (const [key, value] of Object.entries(stubs)) {
    Object.defineProperty(navigator, key, { value, configurable: true, writable: true });
  }
  return () => {
    for (const key of Object.keys(stubs)) delete (navigator as unknown as Record<string, unknown>)[key];
  };
}

/** A promise the test settles by hand, for a drawing still under way. */
function pending<T>() {
  let settle!: (value: T) => void;
  const promise = new Promise<T>((done) => (settle = done));
  return { promise, settle };
}

let created: string[];
let revoked: string[];
/** The keys that reach a listener of the story's kind: on the window, in the bubble phase. */
let storyKeys: string[];
const onStoryKey = (event: KeyboardEvent) => storyKeys.push(event.key);

beforeEach(() => {
  created = [];
  revoked = [];
  storyKeys = [];
  drawn.render.mockReset().mockImplementation(async () => card());
  drawn.toastSuccess.mockReset();
  drawn.toastError.mockReset();
  vi.spyOn(URL, "createObjectURL").mockImplementation(() => {
    const url = `blob:card-${created.length}`;
    created.push(url);
    return url;
  });
  vi.spyOn(URL, "revokeObjectURL").mockImplementation((url) => void revoked.push(url));
  window.addEventListener("keydown", onStoryKey);
});

afterEach(() => {
  window.removeEventListener("keydown", onStoryKey);
  vi.restoreAllMocks();
});

describe("ShareButton", () => {
  it("draws the card and shows it with its words as the alt text", async () => {
    render(ShareButton, { entry: kit, story });

    await trigger().click();

    const image = dialog().getByRole("img");
    await expect.element(image).toHaveAttribute("src", "blob:card-0");
    await expect.element(image).toHaveAttribute("alt", "Your 2026. You changed 36 sensors and 120 sites.");
    expect(drawn.render).toHaveBeenCalledTimes(1);
  });

  it("says while it draws, then says the image is ready, in one status", async () => {
    const drawing = pending<ReturnType<typeof card>>();
    drawn.render.mockReturnValue(drawing.promise);
    render(ShareButton, { entry: kit, story });

    await trigger().click();
    await expect.element(page.getByRole("status")).toHaveTextContent("Making the image");

    drawing.settle(card());
    await expect.element(page.getByRole("status")).toHaveTextContent("The image is ready");
  });

  it("tells the story when the view opens and closes, so the story can hold and resume", async () => {
    const onopenchange = vi.fn();
    render(ShareButton, { entry: kit, story, onopenchange });

    await trigger().click();
    await expect.element(dialog()).toBeVisible();
    expect(onopenchange).toHaveBeenLastCalledWith(true);

    await userEvent.keyboard("{Escape}");
    await expect.element(dialog()).not.toBeInTheDocument();
    expect(onopenchange).toHaveBeenLastCalledWith(false);
    expect(onopenchange).toHaveBeenCalledTimes(2);
  });

  it("keeps the story's keys from the story while the view is open, and Escape closes only the view", async () => {
    render(ShareButton, { entry: kit, story });

    await userEvent.keyboard("{ArrowRight}");
    expect(storyKeys).toEqual(["ArrowRight"]);

    await trigger().click();
    await expect.element(dialog().getByRole("img")).toBeVisible();
    storyKeys = [];
    await userEvent.keyboard("{ArrowRight}");
    await userEvent.keyboard("{ArrowLeft}");
    await userEvent.keyboard("{PageDown}");
    await userEvent.keyboard("{Escape}");

    await expect.element(dialog()).not.toBeInTheDocument();
    expect(storyKeys).toEqual([]);
  });

  it("revokes the image's URL when the view closes", async () => {
    render(ShareButton, { entry: kit, story });

    await trigger().click();
    await expect.element(dialog().getByRole("img")).toBeVisible();
    await userEvent.keyboard("{Escape}");

    await expect.element(dialog()).not.toBeInTheDocument();
    expect(revoked).toEqual(["blob:card-0"]);
  });

  it("revokes the image's URL when the story goes away with the view open", async () => {
    const view = render(ShareButton, { entry: kit, story });

    await trigger().click();
    await expect.element(dialog().getByRole("img")).toBeVisible();
    view.unmount();

    expect(revoked).toEqual(["blob:card-0"]);
  });

  it("drops a drawing that ends after the story went away", async () => {
    const drawing = pending<ReturnType<typeof card>>();
    drawn.render.mockReturnValue(drawing.promise);
    const view = render(ShareButton, { entry: kit, story });

    await trigger().click();
    view.unmount();
    drawing.settle(card());
    await drawing.promise;
    await Promise.resolve();

    expect(created).toEqual([]);
  });

  it("offers the share sheet when the device takes image files", async () => {
    const share = vi.fn().mockResolvedValue(undefined);
    const undo = stubNavigator({ canShare: () => true, share });
    try {
      render(ShareButton, { entry: kit, story });
      await trigger().click();

      await dialog().getByRole("button", { name: "Share", exact: true }).click();

      expect(share).toHaveBeenCalledWith({ files: [expect.any(File)], title: "Your 2026 in review" });
      await expect.element(dialog()).not.toBeInTheDocument();
    } finally {
      undo();
    }
  });

  it("offers a download, and no share sheet, when the device cannot share files", async () => {
    const undo = stubNavigator({ canShare: () => false });
    try {
      render(ShareButton, { entry: kit, story });
      await trigger().click();

      const save = dialog().getByRole("link", { name: "Save image" });
      await expect.element(save).toHaveAttribute("href", "blob:card-0");
      await expect.element(save).toHaveAttribute("download", "nocturne-2026-Kit.png");
      await expect.element(dialog().getByRole("button", { name: "Share", exact: true })).not.toBeInTheDocument();

      await save.click();
      expect(drawn.toastSuccess).not.toHaveBeenCalled();
    } finally {
      undo();
    }
  });

  it("closes the view and says so when the card cannot be drawn", async () => {
    drawn.render.mockRejectedValue(new Error("no canvas"));
    vi.spyOn(console, "error").mockImplementation(() => {});
    render(ShareButton, { entry: kit, story });

    await trigger().click();

    await expect.element(dialog()).not.toBeInTheDocument();
    expect(drawn.toastError).toHaveBeenCalledWith("Could not make the image. Try again.");
  });

  it("shows no button for a slide that has no card", async () => {
    render(ShareButton, { entry: entryOf({ kind: WrappedSlideKind.Readings, seconds: 7 } as WrappedSlide), story });

    await expect.element(trigger()).not.toBeInTheDocument();
  });

  it("offers the coda's card under the coda", async () => {
    const coda = entryOf({ kind: WrappedSlideKind.Coda, seconds: 7, coda: { readings: 98_765 } } as WrappedSlide);
    render(ShareButton, { entry: coda, story, variant: "pill" });

    await page.getByRole("button", { name: "Share your card" }).click();

    await expect.element(dialog().getByRole("heading", { name: "Share your card" })).toBeVisible();
  });
});
