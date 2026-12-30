/**
 * Records which file of water-ui each canvas shows. The library keeps a decoded picture for the
 * next card, so the requests alone do not tell what a card shows. Import it before the first
 * artwork mounts.
 */
const sources = new WeakMap<object, string>();
const drawn = new WeakMap<HTMLCanvasElement, string>();

const fetchReal = window.fetch;
window.fetch = async (...request) => {
  const response = await fetchReal(...request);
  const blob = response.blob.bind(response);
  response.blob = async () => {
    const file = await blob();
    sources.set(file, new URL(response.url).pathname);
    return file;
  };
  return response;
};

const decode = window.createImageBitmap;
window.createImageBitmap = async (...args: unknown[]) => {
  const bitmap = await Reflect.apply(decode, window, args);
  const source = sources.get(args[0] as object);
  if (source) sources.set(bitmap, source);
  return bitmap;
};

const context = CanvasRenderingContext2D.prototype;
const { drawImage } = context;
context.drawImage = function (this: CanvasRenderingContext2D, ...args: unknown[]) {
  const source = sources.get(args[0] as object);
  if (source) drawn.set(this.canvas, source);
  Reflect.apply(drawImage, this, args);
};

/** The folder of the picture on the canvas in `within`, `wash/slate_dark` for example. */
export function drawnPicture(within: Element | null): string | undefined {
  const canvas = within?.querySelector("canvas");
  return canvas ? drawn.get(canvas)?.match(/\/assets\/([\w-]+\/\w+)\//)?.[1] : undefined;
}
