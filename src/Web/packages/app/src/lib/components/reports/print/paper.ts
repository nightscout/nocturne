const A4_MM = { width: 210, height: 297 };

const LETTER_MM = { width: 215.9, height: 279.4 };

/** The `@page` margin in `app.css` (1.2cm). */
export const PAGE_MARGIN_MM = 12;

/**
 * Printable width of an upright sheet inside the `@page` margins: the narrower sheet's width, A4's,
 * less two margins. Letter is 6mm wider, so a report laid out at this width fits either in width.
 */
export const PAPER_CONTENT_MM = Math.min(A4_MM.width, LETTER_MM.width) - 2 * PAGE_MARGIN_MM;

/**
 * Printable height of an upright sheet inside the `@page` margins: Letter's, the shorter sheet,
 * less two margins.
 */
export const PAPER_CONTENT_HEIGHT_MM =
  Math.min(A4_MM.height, LETTER_MM.height) - 2 * PAGE_MARGIN_MM;

export type PrintOrientation = "portrait" | "landscape";

/** Printable width of a sheet turned this way. Sideways, Letter is the narrower one. */
export function paperContentWidthMm(orientation: PrintOrientation): number {
  return orientation === "landscape" ? PAPER_CONTENT_HEIGHT_MM : PAPER_CONTENT_MM;
}

/** CSS pixels in `mm` millimetres, at the 96 px to the inch a browser lays out print at. */
export function millimetresToPx(mm: number): number {
  return (mm * 96) / 25.4;
}
