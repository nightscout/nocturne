/**
 * The app pages a feature film mounts, keyed by composition name (`compositions/feature-<name>/`),
 * fixture (`src/fixtures/features/<name>.json`) and film (`src/features/films/<name>.js`). A
 * feature stacks one or more pages, top to bottom, under one root. `page` is a page's path under
 * the `(authenticated)` route directory; `route` is the address the capture opens. A feature with
 * `stage` films a component in `src/features/stages/` instead of app pages, for a feature that
 * lives outside the web app (a chat bot); it borrows the clock and readings of `fixture`, another
 * feature's recording.
 */
export const features = {
  "alert-simulator": {
    pages: [{ route: "/alerts/simulator", page: "alerts/simulator/+page.svelte" }],
  },
  trackers: {
    pages: [{ route: "/trackers", page: "trackers/+page.svelte" }],
  },
  bots: { stage: "BotChat.svelte", fixture: "alert-simulator" },
  community: { stage: "Community.svelte", fixture: "alert-simulator" },
};
