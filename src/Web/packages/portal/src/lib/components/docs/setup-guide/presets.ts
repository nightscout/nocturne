import type { SavedGuide } from "./guide.svelte.js";

export interface Preset {
  id: string;
  label: string;
  saved: SavedGuide;
}

const base = { open: [], name: "", done: [], aside: [], mapped: true };

/** PROTOTYPE ONLY: the four routes of #7964, already answered. */
export const PRESETS: Preset[] = [
  {
    id: "nightscout",
    label: "1. Nightscout, Loop",
    saved: {
      ...base,
      answers: {
        who: ["self"],
        start: ["nightscout"],
        glucose: ["dexcom"],
        phone: ["iphone"],
        insulin: ["pump"],
        pump: ["omnipod-5"],
        runner: ["loop"],
        places: ["phone", "bed"],
        displays: ["loopfollow", "sugarpixel"],
        people: ["family"],
        hosting: ["managed"],
      },
    },
  },
  {
    id: "newcomer",
    label: "2. New, Dexcom only",
    saved: {
      ...base,
      answers: {
        who: ["self"],
        start: ["new"],
        glucose: ["dexcom"],
        phone: ["iphone"],
        insulin: ["pen"],
        places: ["phone"],
        displays: ["browser"],
        people: ["nobody"],
        hosting: ["managed"],
      },
    },
  },
  {
    id: "parent",
    label: "3. Parent helps Sam",
    saved: {
      ...base,
      name: "Sam",
      answers: {
        who: ["caregiver"],
        start: ["new"],
        glucose: ["dexcom"],
        phone: ["iphone"],
        insulin: ["pump"],
        pump: ["omnipod-5"],
        runner: ["itself"],
        places: ["phone", "bed"],
        displays: ["browser", "clock"],
        people: ["school"],
        hosting: ["managed"],
      },
    },
  },
  {
    id: "self-host",
    label: "4. Own server",
    saved: {
      ...base,
      answers: {
        who: ["self"],
        start: ["new"],
        glucose: ["libre"],
        phone: ["android"],
        insulin: ["pen"],
        places: ["computer"],
        people: ["nobody"],
        hosting: ["self-host"],
        server: ["linux"],
      },
    },
  },
];
