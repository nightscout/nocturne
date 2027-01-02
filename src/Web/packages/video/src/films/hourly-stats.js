/** Figures quoted here come from src/fixtures/hourly-stats.json; re-capturing means re-reading them. */
const GLANCE = 'section[aria-labelledby="hourly-glance"] [data-slot="card"]';
const SHEET = '[role="dialog"] button';

export default {
  intro: {
    title: "Hourly Patterns",
    line: "Every day laid over one clock, to find your best and hardest hours.",
  },
  watch: {
    title: "How to find the hours of the day that are hard",
    description:
      "See time in range for each hour of the day, and which hours have the most highs and lows. Then look at 30 days to check if the same hours are still the hardest.",
    thumbnail: { scene: 1, beat: 0 },
  },
  scenes: [
    {
      selector: GLANCE,
      heading: "At a glance",
      chapter: "Find the hour with the least time in range",
      beats: [
        {
          element: '[data-testid="worst-hours"] li:nth-child(1)',
          at: [0.5, 0.3],
          note: "Over 14 days, 7am to 8am has the least time in range: 54.8%. Its readings go mostly above range.",
        },
      ],
    },
    {
      card: "Hour by hour",
      heading: "Hour by hour",
      chapter: "Read the highs and the lows of each hour",
      beats: [
        {
          at: [0.333, 0.62],
          note: "Each bar is one hour. At 7am, 45.2% of your readings are above range.",
        },
        {
          at: [0.64, 0.8],
          note: "Lows show at the bottom, in orange and red. At 3pm, 6.8% of your readings are below range.",
        },
      ],
    },
    {
      selector: "div.sticky",
      fill: 0.9,
      heading: "A longer view",
      chapter: "Change the report from 14 days to 30 days",
      beats: [
        {
          do: [{ click: 'button[aria-label="Change date range"]' }],
          note: "Two weeks can hide the real pattern. To see more, open the date range.",
        },
        { do: [{ click: SHEET, text: "30 Days" }], note: "Choose 30 days." },
        {
          do: [{ click: SHEET, text: "Apply filters" }],
          note: "Apply, and every hour is worked out again from 30 days of data.",
        },
      ],
    },
    {
      selector: GLANCE,
      heading: "The pattern over 30 days",
      chapter: "See which hours are the hardest over 30 days",
      beats: [
        {
          element: '[data-testid="worst-hours"] li:nth-child(1)',
          at: [0.5, 0.3],
          note: "Over 30 days the picture changes. 7pm to 8pm now has the least time in range: 58.0%.",
        },
        {
          element: '[data-testid="most-below-hours"] li:nth-child(1)',
          at: [0.5, 0.3],
          note: "And 5pm to 6pm has the most time below range: 8.9%. The evening is the hardest part of your day.",
        },
      ],
    },
  ],
};
