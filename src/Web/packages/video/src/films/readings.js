/** Figures quoted here come from src/fixtures/readings.json; re-capturing means re-reading them. */
export default {
  intro: {
    title: "Readings",
    line: "Every glucose reading, with your insulin and carbs, over the days you choose.",
  },
  scenes: [
    {
      card: "Blood glucose",
      focus: [0],
      fill: 0.98,
      heading: "A week of readings",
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
      beats: [
        { at: [0.5638, 0.82], note: "On Tuesday at 5:15pm you ate 84g of carbs for dinner." },
        { at: [0.5648, 0.76], note: "Then you gave a bolus of 8.5U." },
        { at: [0.587, 0.54], note: "Your glucose went up to 201 mg/dL, at 7:05pm." },
      ],
    },
  ],
};
