/**
 * A width in rem as px, to compare a measured width with that of a container query in the
 * stylesheet: Tailwind's are in rem, which grow with the default font size of the browser.
 */
export function remToPx(rem: number): number {
  return rem * Number.parseFloat(getComputedStyle(document.documentElement).fontSize);
}
