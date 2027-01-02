/** Figures quoted here come from src/fixtures/sleep.json; re-capturing means re-reading them. */
export default {
  intro: {
    title: "Sleep & Overnight",
    line: "Your sleep, and what your glucose does while you sleep.",
  },
  watch: {
    title: "How to see what your glucose does while you sleep",
    description:
      "See your time in range at night, and how much your glucose rises before you wake. Then look back over 30 nights, week by week, and at the stages of your sleep.",
    thumbnail: { scene: 0, beat: 0 },
  },
  scenes: [
    {
      selector: 'div[data-slot="card"]:has(dl) + div[data-slot="card"]:has(dl)',
      heading: "Your glucose overnight",
      chapter: "See glucose at night and before you wake",
      beats: [
        {
          element: "dl > div:nth-child(1)",
          note: "Overnight, your glucose is in range 89% of the time.",
        },
        {
          element: "dl > div:nth-child(2)",
          note: "Before you wake, it rises by 22 mg/dL on average.",
        },
      ],
    },
    {
      selector: 'button[aria-label="Change date range"]',
      fill: 0.1,
      heading: "Look further back",
      chapter: "Change the report to 30 days",
      beats: [
        {
          do: [
            { click: 'button[aria-label="Change date range"]' },
            { click: "button", text: "30 Days" },
            { click: "button", text: "Apply filters" },
          ],
          note: "To see more nights, open the date range, pick 30 Days, and apply it.",
        },
      ],
    },
    {
      card: "Weekly breakdown",
      heading: "Week by week",
      chapter: "Compare the nights of each week",
      beats: [
        {
          element: "div.divide-y > div:nth-child(1) > div:first-child",
          note: "Now the report covers 30 nights, and you tracked all of them. Each row is one week.",
        },
        {
          element: "div.divide-y > div:nth-child(4) > div:first-child",
          note: "From Nov 29 to Dec 5 you tracked all 7 nights, with 97% time in range and no lows.",
        },
        {
          element: 'div.divide-y > div:nth-child(4) [aria-label^="Nights in"]',
          note: "Each letter is one night. Select it to open that night's full report.",
        },
      ],
    },
    {
      card: "Sleep composition",
      heading: "Sleep stages, night by night",
      chapter: "See the sleep stages of one night",
      beats: [
        {
          at: [0.916, 0.5],
          note: "On Monday, Dec 21, you slept 7h 55m. 2h 31m of it was deep sleep.",
        },
        {
          element: "div.space-y-4 > div:first-child",
          note: "31% of your sleep is deep. That is above the typical range for adults aged 18 to 39.",
        },
      ],
    },
  ],
};
