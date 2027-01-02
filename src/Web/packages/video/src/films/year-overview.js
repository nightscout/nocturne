/**
 * Figures quoted here come from src/fixtures/year-overview.json; re-capturing means re-reading
 * them.
 */
export default {
  intro: {
    title: "Year Overview",
    line: "Every day of your year in one calendar, colored by your glucose.",
  },
  watch: {
    title: "How to see a whole year of glucose in one calendar",
    description:
      "See a year of glucose as a calendar with one colored square for each day. Change what the colors show, then follow the Glycemia Risk Index from month to month.",
    thumbnail: { scene: 0, beat: 0 },
  },
  scenes: [
    {
      selector: "div:has(> div.mb-3 > h2)",
      fill: 0.6,
      heading: "Your year, day by day",
      chapter: "Read the color of each day",
      beats: [
        {
          at: [0.876, 0.07],
          note: "Each square is one day, colored by your average glucose. Green days are near target: on Nov 22 it was 110 mg/dL.",
        },
        {
          at: [0.782, 0.374],
          note: "Yellow and orange days run higher. On Oct 21 your average was 189 mg/dL.",
        },
      ],
    },
    {
      selector: "div:has(> div.mb-3 > h2)",
      fill: 0.6,
      heading: "Change what the colors show",
      chapter: "Change the colors to time in range",
      beats: [
        {
          do: [
            { click: '.color-focus [data-slot="select-trigger"]' },
            { click: '[role="option"]', text: "Time in range" },
          ],
          note: "This menu sets what the colors show. Here you pick Time in range.",
        },
        {
          element: "div.mb-3",
          at: [0.935, 7.57],
          note: "Now a brighter green means more time in range. Nov 26 is the darkest day: only 55% in range.",
        },
        {
          element: "div.mb-3",
          at: [0.7175, 6.82],
          note: "Sep 9 is one of the brightest, at almost 100%.",
        },
      ],
    },
    {
      selector: "div.mt-4.border-t",
      heading: "Glycemia Risk Index, month by month",
      chapter: "Follow the Glycemia Risk Index month by month",
      beats: [
        {
          element: "dl",
          note: "Your latest Glycemia Risk Index is 23, in zone B. A lower score means less risk.",
        },
        {
          at: [0.17, 0.7],
          note: "Each dot is one month. August to December are so close that they look like one dot, in zone B.",
        },
      ],
    },
  ],
};
