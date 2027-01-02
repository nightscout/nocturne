import { flushSync, mount, unmount } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { replaceState } from "$app/navigation";
import { VIDEOS } from "#lib/data/videos.js";
import VideoWatch from "./VideoWatch.svelte";

const chapters = VIDEOS.agp.chapters;
let component: ReturnType<typeof mount>;
let readyState = 0;
let currentTime = 0;
const play = vi.fn(() => Promise.resolve());

function open(search: string): HTMLVideoElement {
  history.replaceState(null, "", `/docs/videos/agp${search}`);
  component = mount(VideoWatch, { target: document.body, props: { id: "agp", shownOn: [] } });
  flushSync();
  const video = document.querySelector("video");
  if (!video) throw new Error("No player");
  return video;
}

function learnLength(video: HTMLVideoElement) {
  readyState = 1;
  video.dispatchEvent(new Event("loadedmetadata"));
}

const linkTo = (start: number) => {
  const link = document.querySelector<HTMLAnchorElement>(`a[href$="?t=${start}"]`);
  if (!link) throw new Error(`No link to ${start}`);
  return link;
};

const press = (link: HTMLAnchorElement, keys: MouseEventInit = {}) =>
  link.dispatchEvent(
    new MouseEvent("click", { bubbles: true, cancelable: true, button: 0, ...keys })
  );

describe("the page of a video", () => {
  beforeEach(() => {
    readyState = 0;
    currentTime = 0;
    // The test browser has no media: its players know no length and do not move.
    vi.spyOn(HTMLMediaElement.prototype, "currentTime", "get").mockImplementation(
      () => currentTime
    );
    vi.spyOn(HTMLMediaElement.prototype, "currentTime", "set").mockImplementation(
      (seconds) => (currentTime = seconds)
    );
    vi.spyOn(HTMLMediaElement.prototype, "readyState", "get").mockImplementation(() => readyState);
    vi.spyOn(HTMLMediaElement.prototype, "play").mockImplementation(play);
    Element.prototype.scrollIntoView = vi.fn();
  });

  afterEach(async () => {
    await unmount(component);
    vi.restoreAllMocks();
    vi.clearAllMocks();
  });

  it("opens at the moment of the address, once the browser knows the length", () => {
    const video = open(`?t=${chapters[1].start}`);
    expect(video.currentTime).toBe(0);

    learnLength(video);

    expect(video.currentTime).toBe(chapters[1].start);
    expect(play).not.toHaveBeenCalled();
  });

  it("opens at the start without one", () => {
    const video = open("");
    learnLength(video);
    expect(video.currentTime).toBe(0);
  });

  it("plays a chapter from its link, and gives the address of that moment", () => {
    const video = open("");
    learnLength(video);
    const { start } = chapters[2];

    press(linkTo(start));

    expect(video.currentTime).toBe(start);
    expect(play).toHaveBeenCalledOnce();
    expect(replaceState).toHaveBeenCalledWith(`/docs/videos/agp?t=${start}`, {});
  });

  it("leaves a click for a new tab to the browser", () => {
    const video = open("");
    learnLength(video);

    press(linkTo(chapters[2].start), { ctrlKey: true });

    expect(video.currentTime).toBe(0);
    expect(play).not.toHaveBeenCalled();
  });
});
