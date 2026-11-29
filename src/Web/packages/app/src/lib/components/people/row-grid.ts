/**
 * Shared by the column headings and every row of the Now lens: person, glucose, reading age, [last 3 hours], alerts,
 * reservoir, pump battery. From @2xl the cells sit on this grid; below it a row is two lines and the headings are hidden.
 */
export const ROW_GRID =
  "px-3 py-1 @2xl:grid @2xl:items-center @2xl:gap-x-4 @2xl:grid-cols-[minmax(0,1fr)_9rem_6.5rem_3rem_4rem_4.5rem] @4xl:grid-cols-[minmax(0,1fr)_9rem_6.5rem_10rem_3rem_4rem_4.5rem]";

/**
 * The Review lens's counterpart of {@link ROW_GRID}: person, time in ranges, below range, TIR change, [glucose by
 * hour], GMI, CV, wear.
 */
export const REVIEW_ROW_GRID =
  "px-3 py-1 @2xl:grid @2xl:items-center @2xl:gap-x-3 @2xl:grid-cols-[minmax(0,1fr)_8rem_4rem_4.5rem_3.5rem_3rem_3.5rem] @4xl:grid-cols-[minmax(0,1fr)_11rem_4rem_4.5rem_7.5rem_3.5rem_3rem_3.5rem]";

/**
 * On every row. A row off screen skips style and layout, so a sort that moves all 300 rows restyles only the rows on
 * screen. The row is positioned so the person's link stretches over it (PersonSelect).
 */
export const ROW_ITEM =
  "relative border-b transition-colors [content-visibility:auto] [contain-intrinsic-size:auto_3rem] hover:bg-accent/50 has-[a[aria-current=true]]:bg-accent";
