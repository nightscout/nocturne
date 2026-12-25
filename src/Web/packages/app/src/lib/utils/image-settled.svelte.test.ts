import { afterEach, describe, expect, it, vi } from "vitest";
import { imageSettled } from "./image-settled";

const PIXEL =
  "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";
const BROKEN = "data:image/png;base64,AAAA";

let detach: (() => void) | void;

afterEach(() => {
  detach?.();
  document.querySelectorAll("img").forEach((img) => img.remove());
});

function image(src: string): HTMLImageElement {
  const img = document.createElement("img");
  img.src = src;
  document.body.append(img);
  return img;
}

async function settled(src: string): Promise<HTMLImageElement> {
  const img = image(src);
  await new Promise((resolve) => {
    img.onload = img.onerror = resolve;
  });
  img.onload = img.onerror = null;
  return img;
}

function watch(img: HTMLImageElement) {
  const outcome = { loaded: vi.fn(), failed: vi.fn() };
  detach = imageSettled(outcome)(img);
  return outcome;
}

describe("imageSettled", () => {
  it("tells that an image loads or fails after it is attached", async () => {
    const good = watch(image(PIXEL));
    await vi.waitFor(() => expect(good.loaded).toHaveBeenCalled());
    expect(good.failed).not.toHaveBeenCalled();

    const bad = watch(image(BROKEN));
    await vi.waitFor(() => expect(bad.failed).toHaveBeenCalled());
    expect(bad.loaded).not.toHaveBeenCalled();
  });

  it("tells of an image that loaded before it is attached", async () => {
    const { loaded, failed } = watch(await settled(PIXEL));

    await vi.waitFor(() => expect(loaded).toHaveBeenCalledOnce());
    expect(failed).not.toHaveBeenCalled();
  });

  it("tells of an image that failed before it is attached", async () => {
    const { loaded, failed } = watch(await settled(BROKEN));

    await vi.waitFor(() => expect(failed).toHaveBeenCalledOnce());
    expect(loaded).not.toHaveBeenCalled();
  });

  it("does not take a loaded image without a natural width for a failed one", async () => {
    const img = await settled(PIXEL);
    Object.defineProperty(img, "naturalWidth", { value: 0 });
    const { failed } = watch(img);

    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(failed).not.toHaveBeenCalled();
  });

  it("does not hold an earlier failure against the image's next source", async () => {
    const img = await settled(BROKEN);
    const { loaded, failed } = watch(img);
    img.src = PIXEL;

    await vi.waitFor(() => expect(loaded).toHaveBeenCalled());
    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(failed).not.toHaveBeenCalled();
  });

  it("is silent once it is detached", async () => {
    const pending = image(BROKEN);
    const first = watch(pending);
    detach?.();
    const second = watch(await settled(BROKEN));
    detach?.();

    await new Promise((resolve) => setTimeout(resolve, 100));
    expect(first.failed).not.toHaveBeenCalled();
    expect(second.failed).not.toHaveBeenCalled();
  });
});
