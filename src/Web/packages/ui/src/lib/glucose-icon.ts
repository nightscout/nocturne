/**
 * Shared source of truth for the glucose-icon look: a rounded-rect tile filled
 * with the status color, BG value centered on top. The web app favicon
 * (`title-favicon-service`) and the browser extension's toolbar icon draw it here;
 * the desktop companion tray icon mirrors it.
 *
 * Colors are passed in by the caller (it does NOT resolve CSS variables) so the
 * renderer stays reusable across contexts. The caller picks them from the
 * server's status through `glucoseTileVariant` (`@nocturne/ui/glucose`).
 */

export interface GlucoseIconOptions {
  /** Text to render centered in the icon, or null to draw just the background. */
  text: string | null;
  bgColor: string;
  fgColor: string;
  /** Square size in px. Defaults to 32. */
  size?: number;
  /** Corner radius in px. Defaults to 6. */
  radius?: number;
}

/**
 * Render a glucose icon to a PNG data URL. Returns "" when there is no DOM
 * (non-browser).
 */
export function renderGlucoseIcon(opts: GlucoseIconOptions): string {
  if (typeof document === "undefined") return "";

  const size = opts.size ?? 32;
  const canvas = document.createElement("canvas");
  canvas.width = size;
  canvas.height = size;
  const ctx = canvas.getContext("2d");
  if (!ctx) return "";

  paintGlucoseIcon(ctx, opts);
  return canvas.toDataURL("image/png");
}

/**
 * Paint a glucose icon onto a canvas the caller owns, at its top-left corner, for a host
 * with no DOM (an extension service worker's `OffscreenCanvas`). The text scales with
 * `size`, so a 32 px icon matches `renderGlucoseIcon` exactly.
 */
export function paintGlucoseIcon(
  ctx: CanvasRenderingContext2D | OffscreenCanvasRenderingContext2D,
  opts: GlucoseIconOptions,
): void {
  const size = opts.size ?? 32;
  const radius = opts.radius ?? 6;

  ctx.clearRect(0, 0, size, size);

  ctx.beginPath();
  ctx.roundRect(0, 0, size, size, radius);
  ctx.fillStyle = opts.bgColor;
  ctx.fill();

  if (opts.text !== null) {
    ctx.fillStyle = opts.fgColor;
    ctx.textAlign = "center";
    ctx.textBaseline = "middle";

    // Font shrinks as the value gets longer so it always fits.
    const scale = size / 32;
    const px = opts.text.length <= 2 ? 18 : opts.text.length <= 3 ? 14 : 11;
    ctx.font = `bold ${px * scale}px system-ui, sans-serif`;

    ctx.fillText(opts.text, size / 2, size / 2 + scale);
  }
}
