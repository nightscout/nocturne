/** A width in rem as px, to compare a measured width with a container query of the stylesheet. */
export function remToPx(rem: number): number {
  return rem * Number.parseFloat(getComputedStyle(document.documentElement).fontSize);
}
