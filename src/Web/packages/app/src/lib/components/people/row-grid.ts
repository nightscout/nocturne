/**
 * Shared by the column headings and every row of both lenses. From @2xl the cells sit on a grid of
 * the person and the columns shown, which the roster states in `--people-columns` and, for its
 * widest layout, in `--people-columns-wide` (rowGrid); below it a row is two lines and the headings
 * are hidden.
 */
export const ROW_GRID =
  "px-3 py-1 @2xl:grid @2xl:items-center @2xl:gap-x-3 @2xl:grid-cols-(--people-columns) @4xl:grid-cols-(--people-columns-wide)";

/**
 * On every row. A row off screen skips style and layout, so a sort that moves all 300 rows restyles
 * only the rows on screen. The row is positioned so the person's link stretches over it
 * (PersonSelect).
 */
export const ROW_ITEM =
  "relative border-b transition-colors [content-visibility:auto] [contain-intrinsic-size:auto_3rem] hover:bg-accent/50 has-[a[aria-current=true]]:bg-accent has-[a[aria-current=true]]:system-mark";
