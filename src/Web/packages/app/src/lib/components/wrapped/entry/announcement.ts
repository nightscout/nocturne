// The coach mark that keeps the year in review announcement as seen, in a plain module: in a
// .svelte.ts the translation catalog takes such literals for copy.

/** One per year: the next year's review is announced again. */
export const announcementKey = (year: number) => `wrapped.announce.${year}`;
