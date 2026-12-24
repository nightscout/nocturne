import { render } from "vitest-browser-svelte";
import { page, userEvent } from "vitest/browser";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { error } from "@sveltejs/kit";
import { page as pageState } from "$app/state";
import {
  WrappedLinkKind,
  WrappedLinkProblem,
  WrappedSlideKind,
  WrappedUnit,
  type WrappedLinkDto,
  type WrappedSlide,
  type WrappedStory,
} from "@nocturne/api-client";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { overlayFocused } from "#lib/test-utils/overlay-focus.js";
import type { SlideEntry } from "../engine/story.js";
import type { CardSize } from "./card-layout.js";

const drawn = vi.hoisted(() => ({
  render: vi.fn(),
  create: vi.fn(),
  links: [] as WrappedLinkDto[],
  /** The list's `createRefusal`: the code a create would get for who the caller is. */
  refusal: undefined as string | undefined,
  /** What `getSnapshot` answers for its arguments: what the link would publish. */
  snapshot: vi.fn(),
  toastSuccess: vi.fn(),
  toastError: vi.fn(),
}));

vi.mock("./share-card.js", async (importOriginal) => ({
  ...(await importOriginal<typeof import("./share-card.js")>()),
  renderShareCard: (...args: unknown[]) => drawn.render(...args),
}));

vi.mock("#lib/api/wrapped-links.remote.js", async () => {
  const { form } = await import("$app/server");
  return { createWrappedLink: form("unchecked", (data: unknown) => drawn.create(data)) };
});

vi.mock("#lib/api/generated/wrappedLinks.generated.remote.js", () => ({
  getLinks: () => remoteQuery(() => ({ links: drawn.links, createRefusal: drawn.refusal })),
  getSnapshot: (args: unknown) => remoteQuery(() => drawn.snapshot(args)),
}));

vi.mock("svelte-sonner", () => ({
  toast: { success: drawn.toastSuccess, error: drawn.toastError },
}));

import ShareDialog from "./ShareDialog.svelte";

const story: WrappedStory = {
  year: 2026,
  unit: WrappedUnit.Mmol,
  hour12: false,
  rangeLowMgdl: 70,
  rangeHighMgdl: 180,
  days: [],
  slides: [],
};

const entryOf = (slide: WrappedSlide): SlideEntry<WrappedSlide> => ({
  type: "slide",
  chapter: "Numbers",
  seconds: 7,
  slide,
});
const kit = entryOf({
  kind: WrappedSlideKind.Kit,
  seconds: 7,
  kit: { sensors: 36, sites: 120 },
} as WrappedSlide);
const coda = entryOf({
  kind: WrappedSlideKind.Coda,
  seconds: 7,
  coda: { readings: 98_765 },
} as WrappedSlide);

const URL_OF_LINK = "https://wrapped.nocturne.test/ABCDEFGH23456789";

/** What the server would publish: the story stripped, and the card of the slide asked for. */
function published(
  args: { kind: WrappedLinkKind; slideKind?: WrappedSlideKind },
  slides: WrappedSlide[] = [kit.slide, coda.slide]
) {
  const stripped = { ...story, slides };
  const slide = slides.find((s) => s.kind === args.slideKind);
  return {
    story: stripped,
    card: args.kind === WrappedLinkKind.Card && slide ? { slide } : undefined,
  };
}

const card = (size: CardSize) => ({
  file: new File([new Uint8Array([1, 2, 3])], `nocturne-2026-Kit-${size.id}.png`, {
    type: "image/png",
  }),
  text: "Your 2026. You changed 36 sensors and 120 sites.",
});

const linkOf = (over: Partial<WrappedLinkDto> = {}): WrappedLinkDto => ({
  id: "0193a000-0000-7000-8000-000000000001",
  kind: WrappedLinkKind.Card,
  year: 2026,
  slideKind: WrappedSlideKind.Kit,
  final: false,
  url: URL_OF_LINK,
  createdAt: "2026-12-04T01:00:00Z",
  expiresAt: "2027-02-01T00:00:00",
  hasReferral: false,
  isMine: true,
  ...over,
});

const trigger = () => page.getByRole("button", { name: "Share this slide" });
const dialog = () => page.getByRole("dialog");
const sizesDrawn = () => drawn.render.mock.calls.map((call) => (call[3] as CardSize).id);

/** Gives the browser's navigator these members until the returned undo runs. */
function stubNavigator(stubs: Partial<Record<"canShare" | "share" | "clipboard", unknown>>) {
  for (const [key, value] of Object.entries(stubs)) {
    Object.defineProperty(navigator, key, { value, configurable: true, writable: true });
  }
  return () => {
    for (const key of Object.keys(stubs))
      delete (navigator as unknown as Record<string, unknown>)[key];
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
  drawn.links = [];
  drawn.refusal = undefined;
  drawn.snapshot.mockReset().mockImplementation((args) => published(args));
  drawn.render
    .mockReset()
    .mockImplementation(async (_e: unknown, _s: unknown, _h: unknown, size: CardSize) =>
      card(size)
    );
  drawn.create.mockReset().mockImplementation(async () => linkOf());
  drawn.toastSuccess.mockReset();
  drawn.toastError.mockReset();
  pageState.data = { effectivePermissions: ["sharing.manage"] };
  localStorage.clear();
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

describe("ShareDialog: the image", () => {
  it("draws the story card and shows it with its words as the alt text", async () => {
    await render(ShareDialog, { entry: kit, story });

    await trigger().click();

    const image = dialog().getByRole("img", {
      name: "Your 2026. You changed 36 sensors and 120 sites.",
    });
    await expect.element(image).toHaveAttribute("src", "blob:card-0");
    expect(sizesDrawn()).toEqual(["story"]);
  });

  it("draws the 4:5 card when the post format is chosen, once", async () => {
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();
    await expect.element(dialog().getByRole("img").first()).toBeVisible();

    await dialog().getByRole("radio", { name: "Post (4:5)" }).click();
    await expect
      .element(dialog().getByRole("link", { name: "Save image" }))
      .toHaveAttribute("download", "nocturne-2026-Kit-feed.png");
    await dialog().getByRole("radio", { name: "Story (9:16)" }).click();
    await dialog().getByRole("radio", { name: "Post (4:5)" }).click();

    expect(sizesDrawn()).toEqual(["story", "feed"]);
  });

  it("says while it draws, then says the image is ready, in one status", async () => {
    const drawing = pending<ReturnType<typeof card>>();
    drawn.render.mockReturnValue(drawing.promise);
    await render(ShareDialog, { entry: kit, story });

    await trigger().click();
    await expect.element(page.getByRole("status")).toMatchTextContent("Making the image");

    drawing.settle(card({ id: "story" } as CardSize));
    await expect.element(page.getByRole("status")).toMatchTextContent("The image is ready");
  });

  it("tells the story when the view opens and closes, so the story can hold and resume", async () => {
    const onopenchange = vi.fn();
    await render(ShareDialog, { entry: kit, story, onopenchange });

    await trigger().click();
    await expect.element(dialog()).toBeVisible();
    expect(onopenchange).toHaveBeenLastCalledWith(true);

    await userEvent.keyboard("{Escape}");
    await expect.element(dialog()).not.toBeInTheDocument();
    expect(onopenchange).toHaveBeenLastCalledWith(false);
    expect(onopenchange).toHaveBeenCalledTimes(2);
  });

  it("keeps the story's keys from the story while the view is open, and Escape closes only the view", async () => {
    await render(ShareDialog, { entry: kit, story });

    await userEvent.keyboard("{ArrowRight}");
    expect(storyKeys).toEqual(["ArrowRight"]);

    await trigger().click();
    await expect.element(dialog().getByRole("img").first()).toBeVisible();
    storyKeys = [];
    await userEvent.keyboard("{PageDown}");
    await userEvent.keyboard("{Escape}");

    await expect.element(dialog()).not.toBeInTheDocument();
    expect(storyKeys).toEqual([]);
  });

  it("moves between the formats with the arrow keys, and the story gets none of them", async () => {
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();
    await expect.element(dialog().getByRole("img").first()).toBeVisible();
    storyKeys = [];

    (dialog().getByRole("radio", { name: "Story (9:16)" }).element() as HTMLElement).focus();
    await userEvent.keyboard("{ArrowRight}");
    await expect.element(dialog().getByRole("radio", { name: "Post (4:5)" })).toHaveFocus();
    await userEvent.keyboard(" ");

    await expect.element(dialog().getByRole("radio", { name: "Post (4:5)" })).toBeChecked();
    expect(sizesDrawn()).toEqual(["story", "feed"]);
    expect(storyKeys).toEqual([]);
  });

  it("opens where the browser blocks storage", async () => {
    vi.spyOn(window, "localStorage", "get").mockImplementation(() => {
      throw new DOMException("denied", "SecurityError");
    });
    await render(ShareDialog, { entry: kit, story });

    await trigger().click();

    await expect.element(dialog().getByRole("img").first()).toHaveAttribute("src", "blob:card-0");
  });

  it("revokes every image's URL when the view closes", async () => {
    await render(ShareDialog, { entry: kit, story });

    await trigger().click();
    await dialog().getByRole("radio", { name: "Post (4:5)" }).click();
    await expect.element(dialog().getByRole("img").first()).toHaveAttribute("src", "blob:card-1");
    await userEvent.keyboard("{Escape}");

    await expect.element(dialog()).not.toBeInTheDocument();
    expect(revoked.sort()).toEqual(["blob:card-0", "blob:card-1"]);
  });

  it("revokes the image's URL when the story goes away with the view open", async () => {
    const view = await render(ShareDialog, { entry: kit, story });

    await trigger().click();
    await expect.element(dialog().getByRole("img").first()).toBeVisible();
    view.unmount();

    expect(revoked).toEqual(["blob:card-0"]);
  });

  it("drops a drawing that ends after the story went away", async () => {
    const drawing = pending<ReturnType<typeof card>>();
    drawn.render.mockReturnValue(drawing.promise);
    const view = await render(ShareDialog, { entry: kit, story });

    await trigger().click();
    view.unmount();
    drawing.settle(card({ id: "story" } as CardSize));
    await drawing.promise;
    await Promise.resolve();

    expect(created).toEqual([]);
  });

  it("offers the share sheet with the file and the words when the device takes image files", async () => {
    const share = vi.fn().mockResolvedValue(undefined);
    const undo = stubNavigator({ canShare: () => true, share });
    try {
      await render(ShareDialog, { entry: kit, story });
      await trigger().click();

      await dialog().getByRole("button", { name: "Share", exact: true }).click();

      expect(share).toHaveBeenCalledWith({
        files: [expect.any(File)],
        title: "Your 2026 in review",
        text: "My 2026 in review",
      });
      expect(drawn.create).not.toHaveBeenCalled();
    } finally {
      undo();
    }
  });

  it("offers a download, and no share sheet, when the device cannot share files", async () => {
    const undo = stubNavigator({ canShare: () => false });
    try {
      await render(ShareDialog, { entry: kit, story });
      await trigger().click();

      const save = dialog().getByRole("link", { name: "Save image" });
      await expect.element(save).toHaveAttribute("href", "blob:card-0");
      await expect.element(save).toHaveAttribute("download", "nocturne-2026-Kit-story.png");
      await expect
        .element(dialog().getByRole("button", { name: "Share", exact: true }))
        .not.toBeInTheDocument();
    } finally {
      undo();
    }
  });

  it("copies the image where the clipboard takes a PNG, and makes no link", async () => {
    const write = vi.fn().mockResolvedValue(undefined);
    const undo = stubNavigator({ clipboard: { write } });
    try {
      await render(ShareDialog, { entry: kit, story });
      await trigger().click();

      await dialog().getByRole("button", { name: "Copy image" }).click();

      expect(write).toHaveBeenCalledWith([expect.any(ClipboardItem)]);
      expect(drawn.toastSuccess).toHaveBeenCalledWith("Image copied.");
      expect(drawn.create).not.toHaveBeenCalled();
    } finally {
      undo();
    }
  });

  it("hides Copy image where the clipboard does not take a PNG", async () => {
    const supports = vi
      .spyOn(ClipboardItem as unknown as { supports: (type: string) => boolean }, "supports")
      .mockReturnValue(false);
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();

    await expect.element(dialog().getByRole("link", { name: "Save image" })).toBeVisible();
    await expect
      .element(dialog().getByRole("button", { name: "Copy image" }))
      .not.toBeInTheDocument();
    expect(supports).toHaveBeenCalledWith("image/png");
  });

  it("closes the view and says so when the card cannot be drawn", async () => {
    drawn.render.mockRejectedValue(new Error("no canvas"));
    vi.spyOn(console, "error").mockImplementation(() => {});
    await render(ShareDialog, { entry: kit, story });

    await trigger().click();

    await expect.element(dialog()).not.toBeInTheDocument();
    expect(drawn.toastError).toHaveBeenCalledWith("Could not make the image. Try again.");
  });

  it("shows no button for a slide that has no card", async () => {
    await render(ShareDialog, {
      entry: entryOf({ kind: WrappedSlideKind.Readings, seconds: 7 } as WrappedSlide),
      story,
    });

    await expect.element(trigger()).not.toBeInTheDocument();
  });

  it("offers the coda's card under the coda", async () => {
    await render(ShareDialog, { entry: coda, story, variant: "pill" });

    await page.getByRole("button", { name: "Share your card" }).click();

    await expect.element(dialog().getByRole("heading", { name: "Share your card" })).toBeVisible();
  });
});

describe("ShareDialog: the public link", () => {
  const makeLink = () => dialog().getByRole("button", { name: "Make a public link" });
  const confirm = () => dialog().getByRole("button", { name: "Make public link" });

  it("offers no link without the permission to make public links", async () => {
    pageState.data = { effectivePermissions: ["reports.read"] };
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();

    await expect.element(dialog().getByRole("link", { name: "Save image" })).toBeVisible();
    await expect.element(makeLink()).not.toBeInTheDocument();
  });

  it("shows the whole year's pill only to those who may make a public link", async () => {
    pageState.data = { effectivePermissions: ["reports.read"] };
    await render(ShareDialog, { entry: coda, story, variant: "year" });

    await expect
      .element(page.getByRole("button", { name: "Share your whole year" }))
      .not.toBeInTheDocument();
  });

  it("says the demo cannot make public links, and offers none", async () => {
    pageState.data = { effectivePermissions: ["sharing.manage"], refusedAsDemoSubject: true };
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();

    await expect.element(dialog().getByText("The demo cannot make public links.")).toBeVisible();
    await expect.element(makeLink()).not.toBeInTheDocument();
  });

  it("shows no whole year's pill to the demo's visitor", async () => {
    pageState.data = { effectivePermissions: ["sharing.manage"], refusedAsDemoSubject: true };
    await render(ShareDialog, { entry: coda, story, variant: "pill" });
    await render(ShareDialog, { entry: coda, story, variant: "year" });

    await expect.element(page.getByRole("button", { name: "Share your card" })).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Share your whole year" }))
      .not.toBeInTheDocument();
  });

  it("says before any consent why a team's staff cannot make a link", async () => {
    drawn.refusal = "caller_access_from_team";
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();

    await expect
      .element(
        dialog().getByText(
          "You have access to this site only through a team, so you cannot make a public link."
        )
      )
      .toBeVisible();
    await expect.element(makeLink()).not.toBeInTheDocument();
  });

  it("shows no whole year's pill to a caller the list says cannot make a link", async () => {
    drawn.refusal = "wrapped_link_access_ends";
    await render(ShareDialog, { entry: coda, story, variant: "pill" });
    await render(ShareDialog, { entry: coda, story, variant: "year" });

    await expect.element(page.getByRole("button", { name: "Share your card" })).toBeVisible();
    await expect
      .element(page.getByRole("button", { name: "Share your whole year" }))
      .not.toBeInTheDocument();
  });

  it("asks to sign in again on a session someone else started", async () => {
    pageState.data = { effectivePermissions: ["sharing.manage"], isHandedOffSession: true };
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();

    await expect.element(dialog().getByText("Sign in again to make a public link.")).toBeVisible();
    await expect.element(makeLink()).not.toBeInTheDocument();
  });

  it("says what a card's link shows and uploads nothing until the person agrees", async () => {
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();

    await makeLink().click();

    await expect
      .element(dialog().getByRole("heading", { name: "Make a public link to this image" }))
      .toBeVisible();
    await expect
      .element(
        dialog().getByText(
          "Anyone with the link can see this image. It shows only what this slide shows."
        )
      )
      .toBeVisible();
    await expect
      .element(dialog().getByText("The link stops working on February 1, 2027."))
      .toBeVisible();
    expect(sizesDrawn()).toEqual(["story"]);
    expect(drawn.create).not.toHaveBeenCalled();

    await dialog().getByRole("button", { name: "Cancel" }).click();
    await expect.element(makeLink()).toBeVisible();
    expect(drawn.create).not.toHaveBeenCalled();
  });

  it("moves focus to each step as it changes, and says when the link is ready", async () => {
    const making = pending<WrappedLinkDto>();
    drawn.create.mockReturnValue(making.promise);
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();

    await makeLink().click();
    const title = dialog().getByRole("heading", { name: "Make a public link to this image" });
    await expect.element(title).toHaveFocus();
    await expect
      .element(dialog())
      .toHaveAccessibleDescription(
        "Anyone with the link can see this image. It shows only what this slide shows."
      );

    await dialog().getByRole("button", { name: "Cancel" }).click();
    await expect.element(makeLink()).toHaveFocus();

    await makeLink().click();
    await confirm().click();
    await expect.element(title).toHaveFocus();
    await expect
      .element(page.getByRole("status"))
      .toMatchTextContent("Making the link: sending its images");

    making.settle(linkOf());
    await expect.element(dialog().getByRole("heading", { name: "Public link" })).toHaveFocus();
    await expect.element(dialog().getByText("The link is ready")).toBeInTheDocument();
  });

  it("uploads the 4:5 card and the preview once agreed, then shows the link and its preview", async () => {
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();
    await makeLink().click();

    await confirm().click();

    await expect.element(dialog().getByText(URL_OF_LINK)).toBeVisible();
    expect(drawn.create).toHaveBeenCalledTimes(1);
    const sent = drawn.create.mock.calls[0]![0] as Record<string, unknown>;
    expect(sent).toMatchObject({ kind: "card", year: "2026", slideKind: WrappedSlideKind.Kit });
    expect((sent.card as File).name).toBe("nocturne-2026-Kit-feed.png");
    expect((sent.preview as File).name).toBe("nocturne-2026-Kit-preview.png");
    await expect
      .element(
        dialog().getByRole("img", { name: "The preview that other sites show for the link" })
      )
      .toHaveAttribute("src", `${URL_OF_LINK}/preview.png`);
  });

  it("offers the link to copy, and puts the places to post it behind one More menu, every value encoded", async () => {
    const write = vi.fn().mockResolvedValue(undefined);
    const undo = stubNavigator({ clipboard: { writeText: write, write } });
    const opened = vi.spyOn(window, "open").mockReturnValue(null);
    try {
      drawn.links = [linkOf()];
      await render(ShareDialog, { entry: kit, story });
      await trigger().click();

      await dialog().getByRole("button", { name: "Copy link" }).click();
      expect(write).toHaveBeenCalledWith(URL_OF_LINK);
      await expect
        .element(dialog().getByRole("link", { name: "X", exact: true }))
        .not.toBeInTheDocument();

      await dialog().getByRole("button", { name: "More" }).click();
      const menu = page.getByRole("menu");
      for (const name of [
        "X",
        "Bluesky",
        "Threads",
        "Facebook",
        "Reddit",
        "WhatsApp",
        "Telegram",
        "LinkedIn",
        "Mastodon",
      ]) {
        await expect.element(menu.getByRole("menuitem", { name, exact: true })).toBeVisible();
      }
      await menu.getByRole("menuitem", { name: "X", exact: true }).click();

      expect(opened).toHaveBeenCalledTimes(1);
      const [href, name, features] = opened.mock.calls[0]!;
      expect(new URL(String(href)).searchParams.get("url")).toBe(URL_OF_LINK);
      expect(new URL(String(href)).searchParams.get("text")).toBe("My 2026 in review");
      expect([name, features]).toEqual(["_blank", "noopener,noreferrer"]);
      await expect.element(menu).not.toBeInTheDocument();
      expect(drawn.create).not.toHaveBeenCalled();
    } finally {
      undo();
    }
  });

  it("leaves the More menu its keys and keeps the story's from the story: Escape closes only the menu, and Space chooses", async () => {
    const opened = vi.spyOn(window, "open").mockReturnValue(null);
    drawn.links = [linkOf()];
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();
    const more = dialog().getByRole("button", { name: "More" });

    await more.click();
    await overlayFocused();
    await userEvent.keyboard("{Escape}");
    await expect.element(page.getByRole("menu")).not.toBeInTheDocument();
    await expect.element(dialog()).toBeVisible();

    await more.click();
    await overlayFocused();
    storyKeys = [];
    for (const key of ["{ArrowRight}", "{ArrowLeft}", "{PageDown}", "{PageUp}"])
      await userEvent.keyboard(key);
    expect(storyKeys).toEqual([]);
    await expect.element(page.getByRole("menu")).toBeVisible();
    (page.getByRole("menuitem", { name: "Bluesky" }).element() as HTMLElement).focus();
    await userEvent.keyboard(" ");
    expect(opened).toHaveBeenCalledExactlyOnceWith(
      expect.stringContaining("bsky.app"),
      "_blank",
      "noopener,noreferrer"
    );
    await expect.element(dialog()).toBeVisible();
  });

  it("gives the focus to the Mastodon field only when the menu choice opened it", async () => {
    vi.spyOn(window, "open").mockReturnValue(null);
    drawn.links = [linkOf()];
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();
    const more = dialog().getByRole("button", { name: "More" });
    await more.click();
    await page.getByRole("menuitem", { name: "Mastodon", exact: true }).click();
    const server = dialog().getByLabelText("Your Mastodon server");
    await expect.element(server).toHaveFocus();

    await more.click();
    await page.getByRole("menuitem", { name: "X", exact: true }).click();

    await expect.element(more).toHaveFocus();
  });

  it("fits a phone's width with the link and its actions shown", async () => {
    await page.viewport(390, 844);
    const undo = stubNavigator({ share: vi.fn(), canShare: () => true });
    try {
      drawn.links = [linkOf({ url: `${URL_OF_LINK}${"X".repeat(80)}` })];
      await render(ShareDialog, { entry: kit, story });
      await trigger().click();
      await expect.element(dialog().getByRole("button", { name: "Share link" })).toBeVisible();

      const box = dialog().element() as HTMLElement;
      expect(box.scrollWidth).toBeLessThanOrEqual(box.clientWidth);
      expect(box.getBoundingClientRect().right).toBeLessThanOrEqual(390);
      for (const action of ["Copy link", "Share link", "More"]) {
        expect(
          dialog().getByRole("button", { name: action }).element().getBoundingClientRect().right
        ).toBeLessThanOrEqual(390);
      }
    } finally {
      undo();
      await page.viewport(414, 896);
    }
  });

  it("shows the link it made when the view opens again, and makes no second one", async () => {
    const view = await render(ShareDialog, { entry: kit, story });
    await trigger().click();
    await makeLink().click();
    await confirm().click();
    await expect.element(dialog().getByText(URL_OF_LINK)).toBeVisible();
    await userEvent.keyboard("{Escape}");
    await expect.element(dialog()).not.toBeInTheDocument();

    await trigger().click();

    await expect.element(dialog().getByText(URL_OF_LINK)).toBeVisible();
    await expect
      .element(dialog().getByText("The link stops working on February 1, 2027."))
      .toBeVisible();
    await expect.element(dialog().getByRole("button", { name: "Copy link" })).toBeVisible();
    await expect.element(makeLink()).not.toBeInTheDocument();
    expect(drawn.create).toHaveBeenCalledTimes(1);

    // The story's top bar keeps one view as its slides change: another slide has no link of its own.
    await userEvent.keyboard("{Escape}");
    await view.rerender({ entry: coda });
    await trigger().click();
    await expect.element(makeLink()).toBeVisible();
    await expect.element(dialog().getByText(URL_OF_LINK)).not.toBeInTheDocument();
    await userEvent.keyboard("{Escape}");
    await view.rerender({ entry: kit });
    await trigger().click();
    await expect.element(dialog().getByText(URL_OF_LINK)).toBeVisible();
    expect(drawn.create).toHaveBeenCalledTimes(1);
  });

  it("says each stage while the link is made: its images drawn, then sent", async () => {
    const feed = pending<ReturnType<typeof card>>();
    const sending = pending<WrappedLinkDto>();
    drawn.render.mockImplementation(async (_e: unknown, _s: unknown, _h: unknown, size: CardSize) =>
      size.id === "feed" ? feed.promise : card(size)
    );
    drawn.create.mockReturnValue(sending.promise);
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();
    await makeLink().click();

    await confirm().click();
    await expect
      .element(page.getByRole("status"))
      .toMatchTextContent("Making the link: drawing its images");
    await expect
      .element(dialog().getByText("Making the link: drawing its images", { exact: true }).first())
      .toBeVisible();
    await expect.element(confirm()).toBeDisabled();

    feed.settle(card({ id: "feed" } as CardSize));
    await expect
      .element(dialog().getByText("Making the link: sending its images", { exact: true }).first())
      .toBeVisible();

    sending.settle(linkOf());
    await expect.element(page.getByRole("status")).toMatchTextContent("The link is ready");
  });

  it("reuses the link that still works and makes no new one", async () => {
    drawn.links = [
      linkOf({
        id: "old",
        slideKind: WrappedSlideKind.Readings,
        url: "https://wrapped.nocturne.test/OTHER",
      }),
      linkOf(),
    ];
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();

    await expect.element(dialog().getByText(URL_OF_LINK)).toBeVisible();
    await expect.element(makeLink()).not.toBeInTheDocument();
    expect(sizesDrawn()).toEqual(["story"]);
  });

  it("does not reuse a link someone else made, and asks for consent to make the caller's own", async () => {
    drawn.links = [linkOf({ isMine: false, createdByName: "Sam" })];
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();

    await expect.element(makeLink()).toBeVisible();
    await expect.element(dialog().getByText(URL_OF_LINK)).not.toBeInTheDocument();

    await makeLink().click();
    await expect
      .element(dialog().getByRole("heading", { name: "Make a public link to this image" }))
      .toBeVisible();
  });

  it("shows the day the link stops working in the site's time zone, not the viewer's", async () => {
    drawn.links = [linkOf({ expiresAt: "2027-01-31T13:00:00Z" })];
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();

    await expect
      .element(dialog().getByText("The link stops working on February 1, 2027."))
      .toBeVisible();
  });

  it("gives each dialog on the page its own form", async () => {
    drawn.create.mockImplementation(async () =>
      linkOf({ kind: WrappedLinkKind.Story, slideKind: undefined })
    );
    await render(ShareDialog, { entry: coda, story, variant: "pill" });
    await render(ShareDialog, { entry: coda, story, variant: "year" });

    const actionOf = async (button: string) => {
      await page.getByRole("button", { name: button }).click();
      await expect.element(dialog()).toBeVisible();
      const action = dialog().element().querySelector("form[action]")?.getAttribute("action");
      await userEvent.keyboard("{Escape}");
      await expect.element(dialog()).not.toBeInTheDocument();
      return action;
    };

    const year = await actionOf("Share your whole year");
    const card = await actionOf("Share your card");
    expect(year).toMatch(/^\?\/remote=stub\//);
    expect(card).toMatch(/^\?\/remote=stub\//);
    expect(year).not.toBe(card);
  });

  it("does not reuse a deleted link", async () => {
    drawn.links = [linkOf({ url: undefined, revokedAt: "2026-12-04T02:00:00Z" })];
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();

    await expect.element(makeLink()).toBeVisible();
  });

  it("shares the link through the device's sheet with its words, apart from the image", async () => {
    const share = vi.fn().mockResolvedValue(undefined);
    const undo = stubNavigator({ share, canShare: () => true });
    try {
      drawn.links = [linkOf()];
      await render(ShareDialog, { entry: kit, story });
      await trigger().click();

      await dialog().getByRole("button", { name: "Share link" }).click();

      expect(share).toHaveBeenCalledWith({ url: URL_OF_LINK, text: "My 2026 in review" });
    } finally {
      undo();
    }
  });

  it("draws a crew card's uploads from what the link publishes, so they carry counts and no name", async () => {
    const names = [{ name: "Alex Example" }, { name: "Sam Sample" }];
    const crew = entryOf({
      kind: WrappedSlideKind.Crew,
      seconds: 7,
      crew: { people: names, total: 2 },
    } as WrappedSlide);
    const strippedCrew = { ...crew.slide, crew: { people: [], total: 2 } } as WrappedSlide;
    drawn.snapshot.mockImplementation((args) => published(args, [strippedCrew]));
    drawn.create.mockImplementation(async () => linkOf({ slideKind: WrappedSlideKind.Crew }));
    await render(ShareDialog, { entry: crew, story: { ...story, slides: [crew.slide] } });
    await trigger().click();
    await makeLink().click();

    await confirm().click();

    await expect.element(dialog().getByText(URL_OF_LINK)).toBeVisible();
    expect(drawn.snapshot).toHaveBeenCalledWith({
      year: 2026,
      kind: WrappedLinkKind.Card,
      slideKind: WrappedSlideKind.Crew,
    });
    const uploads = drawn.render.mock.calls.filter((call) =>
      ["feed", "preview"].includes((call[3] as CardSize).id)
    );
    expect(uploads.map((call) => (call[3] as CardSize).id).sort()).toEqual(["feed", "preview"]);
    for (const call of uploads) {
      expect(call[5]).toMatchObject({
        slide: { kind: WrappedSlideKind.Crew, crew: { people: [], total: 2 } },
      });
      for (const { name } of names) expect(JSON.stringify(call[5])).not.toContain(name);
    }
  });

  it("offers no link to a slide the published story does not have, and says why", async () => {
    drawn.snapshot.mockImplementation((args) => published(args, [coda.slide]));
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();

    await expect.element(dialog().getByText("This slide cannot have a public link.")).toBeVisible();
    await expect.element(makeLink()).not.toBeInTheDocument();
  });

  it("says why the link cannot be made when the snapshot is refused", async () => {
    drawn.snapshot.mockImplementation(() => ({ refusal: WrappedLinkProblem.NoGlucoseAccess }));
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();

    await expect
      .element(dialog().getByText("You cannot see glucose data, so you cannot make a public link."))
      .toBeVisible();
    await expect.element(makeLink()).not.toBeInTheDocument();
  });

  it("says the images are too large when the web server or the API refuses their size", async () => {
    for (const refusal of [
      () => error(413, "Payload Too Large"),
      () => error(413, "Request rejected", { code: WrappedLinkProblem.InvalidImage } as App.Error),
    ]) {
      drawn.create.mockImplementation(async () => {
        throw refusal();
      });
      const view = await render(ShareDialog, { entry: kit, story });
      await trigger().click();
      await makeLink().click();

      await confirm().click();

      await expect
        .element(dialog().getByRole("alert"))
        .toMatchTextContent("The images are too large for a public link.");
      await expect.element(dialog().getByText("Payload Too Large")).not.toBeInTheDocument();
      view.unmount();
    }
  });

  it("says why the server refused the link", async () => {
    drawn.create.mockImplementation(async () => {
      throw error(409, "Too many links", { code: "wrapped_too_many_links" } as App.Error);
    });
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();
    await makeLink().click();

    await confirm().click();

    await expect
      .element(dialog().getByRole("alert"))
      .toMatchTextContent(
        "Your site has 100 links that work. Delete a link in the settings, then try again."
      );
  });

  it("links the whole story from the coda's second pill, with the story's consent", async () => {
    drawn.create.mockImplementation(async () =>
      linkOf({ kind: WrappedLinkKind.Story, slideKind: undefined })
    );
    await render(ShareDialog, { entry: coda, story, variant: "year" });

    await page.getByRole("button", { name: "Share your whole year" }).click();
    await expect
      .element(dialog().getByRole("heading", { name: "Share your year in review" }))
      .toBeVisible();
    await makeLink().click();

    await expect
      .element(dialog().getByRole("heading", { name: "Make a public link to your year in review" }))
      .toBeVisible();
    for (const line of [
      "Anyone with the link can play your full year in review.",
      "It shows glucose values, insulin and meal counts, the devices you use, and dates and times from your year.",
      "It also shows your steps, heart rate and sleep times, and how many people help you and answer your alerts.",
      "It does not show your name or the names of the people who help you.",
      "The link stops working on February 1, 2027. You can delete it before then.",
    ]) {
      await expect.element(dialog().getByText(line)).toBeVisible();
    }

    await confirm().click();
    await expect.element(dialog().getByText(URL_OF_LINK)).toBeVisible();
    const sent = drawn.create.mock.calls[0]![0] as Record<string, unknown>;
    expect(sent.kind).toBe("story");
    expect(sent.slideKind).toBeUndefined();
  });

  it("asks for a Mastodon server once, refuses anything but a host name, and keeps it", async () => {
    const opened = vi.spyOn(window, "open").mockReturnValue(null);
    drawn.links = [linkOf()];
    const view = await render(ShareDialog, { entry: kit, story });
    await trigger().click();

    await dialog().getByRole("button", { name: "More" }).click();
    await page.getByRole("menuitem", { name: "Mastodon", exact: true }).click();
    const server = dialog().getByLabelText("Your Mastodon server");
    await expect.element(server).toHaveFocus();
    await server.fill("https://evil.example/share?x=");
    await dialog().getByRole("button", { name: "Post on Mastodon" }).click();
    await expect
      .element(
        dialog().getByText("Enter only the name of the server, for example mastodon.social.")
      )
      .toBeVisible();
    expect(opened).not.toHaveBeenCalled();

    await server.fill("Mastodon.Social");
    await dialog().getByRole("button", { name: "Post on Mastodon" }).click();
    expect(opened).toHaveBeenCalledTimes(1);
    const [href, name, features] = opened.mock.calls[0]!;
    expect(new URL(String(href)).origin).toBe("https://mastodon.social");
    expect(new URL(String(href)).searchParams.get("text")).toBe(`My 2026 in review ${URL_OF_LINK}`);
    expect([name, features]).toEqual(["_blank", "noopener,noreferrer"]);

    view.unmount();
    await render(ShareDialog, { entry: kit, story });
    await trigger().click();
    await dialog().getByRole("button", { name: "More" }).click();
    await page.getByRole("menuitem", { name: "Mastodon", exact: true }).click();
    expect(opened).toHaveBeenCalledTimes(2);
    expect(String(opened.mock.calls[1]![0])).toMatch(/^https:\/\/mastodon\.social\/share\?/);

    await dialog().getByRole("button", { name: "More" }).click();
    await page.getByRole("menuitem", { name: "Change Mastodon server" }).click();
    await expect
      .element(dialog().getByLabelText("Your Mastodon server"))
      .toHaveValue("mastodon.social");
  });
});
