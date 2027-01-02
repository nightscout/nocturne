/** Figures quoted here come from src/fixtures/week-to-week.json; re-capturing means re-reading them. */
const CHART = ".rounded-sm.border.p-4";

export default {
  intro: {
    title: "Week to Week",
    line: "Each day of the week as its own line, on one 24-hour axis.",
  },
  watch: {
    title: "How to compare the days of your week",
    description:
      "Each day of the week is a line of its own on one 24-hour chart. See where the days are alike and where they differ, then go back a week and compare the two.",
    thumbnail: { scene: 0, beat: 1 },
  },
  scenes: [
    {
      selector: CHART,
      heading: "This week",
      chapter: "Read one line for each day of the week",
      beats: [
        {
          at: [0.159, 0.7],
          note: "Each line is one day of the week. At 3am the seven lines are close together, from 96 to 122 mg/dL.",
        },
        {
          at: [0.9215, 0.05],
          note: "The highest point of the week is on Saturday: 325 mg/dL at 10:05pm.",
        },
      ],
    },
    {
      selector: '[class="@container space-y-6"]',
      heading: "Compare with last week",
      chapter: "Go back one week",
      beats: [
        {
          do: [{ click: "button:has(.lucide-chevron-left)" }],
          note: "To compare, step back one week with the arrow.",
        },
      ],
    },
    {
      selector: CHART,
      heading: "Last week",
      chapter: "Find the highest and the lowest point of last week",
      beats: [
        {
          at: [0.874, 0.144],
          note: "Last week, the highest point was 311 mg/dL, on Tuesday at 9pm.",
        },
        {
          at: [0.6625, 0.8],
          note: "Last Monday went down to 41 mg/dL, at 3:35pm. This Monday never went below 58.",
        },
      ],
    },
  ],
};
