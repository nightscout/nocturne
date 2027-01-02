/** Figures quoted here come from src/fixtures/comparison.json; re-capturing means re-reading them. */
const PICKER = 'div[data-slot="card"]:has(#cmp-preset)';
/** The rows of the table follow its header and the heading of their group. */
const IN_RANGE = '[data-testid="comparison-row"]:nth-child(5)';
const RISK_INDEX = '[data-testid="comparison-row"]:nth-child(12)';
const BAR = '[data-testid="comparison-bar"]';
const SIDE = (n) => `[data-testid="comparison-side"]:nth-child(${n}) [data-testid="stacked-bar"]`;

export default {
  intro: { title: "Comparison", line: "Put two periods side by side, and see what changed." },
  watch: {
    title: "How to compare two periods of your diabetes data",
    description:
      "Put the last 14 days next to the 14 days before, then choose two longer periods. See what changed in time in range and in the Glycemia Risk Index score.",
    thumbnail: { scene: 0, beat: 0 },
  },
  scenes: [
    {
      selector: IN_RANGE,
      fill: 0.98,
      heading: "Two weeks against two weeks",
      chapter: "Compare the last 14 days with the 14 days before",
      beats: [
        {
          element: BAR,
          note: "The report opens on the last 14 days against the 14 days before. Time in range went from 76.5% to 79.9%.",
        },
      ],
    },
    {
      selector: PICKER,
      heading: "Choose the periods",
      chapter: "Choose two longer periods to compare",
      beats: [
        { do: [{ click: "#cmp-preset" }], note: "To compare other periods, open the presets." },
        {
          do: [{ click: '[role="option"]', text: "Last 30 vs prior 30 days" }],
          note: "Choose the last 30 days against the 30 days before.",
        },
      ],
    },
    {
      selector: IN_RANGE,
      fill: 0.98,
      heading: "What changed",
      chapter: "See how time in range changed",
      beats: [
        {
          element: BAR,
          note: "The table updates at once. Over 30 days, time in range went from 81.0% to 78.7%.",
        },
      ],
    },
    {
      selector: RISK_INDEX,
      fill: 0.98,
      heading: "What changed",
      chapter: "See how the Glycemia Risk Index changed",
      beats: [
        {
          element: BAR,
          note: "Your Glycemia Risk Index rose from 21 to 24. A bar to the right means higher, and here lower is better.",
        },
      ],
    },
    {
      selector: '.grid:has(> [data-testid="comparison-side"])',
      heading: "Time in range, side by side",
      chapter: "See time in range for the two periods side by side",
      beats: [
        { element: SIDE(1), note: "In the earlier 30 days, 81% of your readings were in range." },
        {
          element: SIDE(2),
          note: "In the last 30 days, 79% are in range, and the red very high band is larger.",
        },
      ],
    },
  ],
};
