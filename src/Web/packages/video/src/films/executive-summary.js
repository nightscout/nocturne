/**
 * Figures quoted here come from src/fixtures/executive-summary.json; re-capturing means re-reading
 * them.
 */
const STRIP = 'div[data-slot="card"]:has(> dl)';
const FIGURE = (n) => `dl > div:nth-child(${n})`;
const SHEET = '[role="dialog"] button';

export default {
  intro: {
    title: "Executive Summary",
    line: "Your most important numbers on one page, for the period you choose.",
  },
  watch: {
    title: "How to see your most important numbers on one page",
    description:
      "See your time in range, its target and your other main figures on one page. Then change the period from 14 days to 30 days and read what the report finds.",
    thumbnail: { scene: 0, beat: 0 },
  },
  scenes: [
    {
      selector: STRIP,
      fill: 0.96,
      heading: "The key numbers",
      chapter: "Read time in range and its target",
      beats: [
        {
          element: FIGURE(1),
          note: "The report opens on the last 14 days. Your time in range is 80%, and its target is 70% or more.",
        },
      ],
    },
    {
      selector: "div.sticky",
      fill: 0.9,
      heading: "Choose the period",
      chapter: "Change the report from 14 days to 30 days",
      beats: [
        {
          do: [{ click: 'button[aria-label="Change date range"]' }],
          note: "To see a longer time, open the date range at the top of the report.",
        },
        {
          do: [{ click: SHEET, text: "30 Days" }],
          note: "Choose 30 days. The calendar shows the days it covers.",
        },
        {
          do: [{ click: SHEET, text: "Apply filters" }],
          note: "Apply, and the whole report loads again.",
        },
      ],
    },
    {
      selector: STRIP,
      fill: 0.96,
      heading: "The same page, for 30 days",
      chapter: "Compare 30 days with 14 days",
      beats: [
        {
          element: FIGURE(1),
          note: "Every figure now covers 30 days. Your time in range is 79%, against 80% over 14 days.",
        },
      ],
    },
    {
      card: "Time in range",
      heading: "Time in range",
      chapter: "See the hours in range, low and high on an average day",
      beats: [
        {
          element: ".grid-cols-3",
          note: "On an average day, that is 18 hours 53 minutes in range, 32 minutes low and 4 hours 35 minutes high.",
        },
      ],
    },
    {
      card: "What your data is telling us",
      heading: "What your data tells you",
      chapter: "Read what the report finds in 30 days of data",
      beats: [
        {
          element: '[data-slot="card-content"] > div:nth-child(3)',
          at: [0.3, 0.7],
          note: "Over 30 days, the report finds that every figure is within its consensus target.",
        },
      ],
    },
  ],
};
