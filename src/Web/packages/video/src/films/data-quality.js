/** Figures quoted here come from src/fixtures/data-quality.json; re-capturing means re-reading them. */
const STRIP = '[data-slot="card"]:has(> dl)';

export default {
  intro: {
    title: "Data Quality",
    line: "Find readings that may come from the sensor, not from your glucose.",
  },
  watch: {
    title: "How to find false lows from lying on your sensor",
    description:
      "When you sleep on a sensor, it can show a low that is not real: a compression low. See how to search a night for these readings, and how to review each one.",
    thumbnail: { scene: 1, beat: 1 },
  },
  scenes: [
    {
      selector: STRIP,
      heading: "Compression lows to review",
      chapter: "See how many possible false lows wait for a review",
      beats: [
        {
          element: "dl > div:first-child",
          at: [0.3, 0.75],
          note: "A compression low is a false low reading when you sleep on the sensor. Possible ones wait here for your review. Now there is 1.",
        },
      ],
    },
    {
      card: "Run detection",
      heading: "Scan your nights",
      chapter: "Search a night for false lows",
      beats: [
        {
          do: [{ type: "#start-date", text: "2026-12-20" }],
          note: "To scan a night for compression lows, pick its date. Add an end date to scan more nights.",
        },
        {
          do: [{ click: "button", text: "Run detection" }],
          note: "Then select Run detection. A notice shows how many wait for review.",
        },
      ],
    },
    {
      selector: STRIP,
      heading: "Review what it found",
      chapter: "See what the search found",
      beats: [
        {
          element: "dl > div:first-child",
          at: [0.3, 0.75],
          note: "It found 1 more possible compression low. Now 2 wait here for your review.",
        },
      ],
    },
    {
      selector: '[data-slot="card"]:has(a[href$="compression-lows"])',
      heading: "Accept or dismiss",
      chapter: "Accept a false low, or dismiss a real one",
      beats: [
        {
          element: "p.font-medium",
          at: [0.5, 2.6],
          note: "For each one, accept it as a false low, or dismiss it as a real low. Statistics do not use the readings of one you accept.",
        },
      ],
    },
  ],
};
