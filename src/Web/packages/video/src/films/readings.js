/** Figures quoted here come from src/fixtures/readings.json; re-capturing means re-reading them. */
export default {
  intro: {
    title: "Readings",
    line: "Every glucose reading, with your insulin and carbs, over the days you choose.",
  },
  watch: {
    title: "How to see every glucose reading with insulin and carbs",
    description:
      "See each glucose reading of a week as a dot on one chart. Then choose a shorter period, and follow one dinner: the carbs, the bolus and the glucose after it.",
    thumbnail: { scene: 2, beat: 0 },
  },
  scenes: [
    {
      card: "Blood glucose",
      focus: [0],
      fill: 0.98,
      heading: "A week of readings",
      chapter: "See a week of glucose readings on one chart",
      beats: [
        {
          at: [0.4225, 0.17],
          note: "Each dot is one reading, colored by range. The highest is 325 mg/dL, on Saturday at 10:05pm.",
        },
      ],
    },
    {
      card: "Blood glucose",
      heading: "Choose the days",
      chapter: "Change the chart to 3 days",
      beats: [
        {
          do: [
            { click: 'button[aria-label="Change date range"]' },
            { click: "button", text: "3 Days" },
          ],
          note: "To look closer, open the date range and choose 3 days.",
        },
        {
          do: [{ click: "button", text: "Apply filters" }],
          note: "Apply it, and the chart shows only those days.",
        },
      ],
    },
    {
      card: "Blood glucose",
      focus: [0],
      fill: 0.98,
      heading: "Three days, in detail",
      chapter: "Follow a dinner, its bolus and the glucose after it",
      beats: [
        { at: [0.5638, 0.82], note: "On Tuesday at 5:15pm you ate 84g of carbs for dinner." },
        { at: [0.5648, 0.76], note: "Then you gave a bolus of 8.5U." },
        { at: [0.587, 0.54], note: "Your glucose went up to 201 mg/dL, at 7:05pm." },
      ],
    },
  ],
};
