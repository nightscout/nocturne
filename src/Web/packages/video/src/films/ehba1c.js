/** Figures quoted here come from src/fixtures/ehba1c.json; re-capturing means re-reading them. */
export default {
  intro: {
    title: "Estimated HbA1c",
    line: "What a lab HbA1c test would read, estimated for each day.",
  },
  watch: {
    title: "How to compare your estimated HbA1c with a lab result",
    description:
      "See how Nocturne estimates your HbA1c from your sensor readings, and how the estimate changes over time. Then add a result from the lab and compare the two.",
    thumbnail: { scene: 0, beat: 1 },
  },
  scenes: [
    {
      card: "Estimated HbA1c",
      heading: "How the estimate works",
      chapter: "How the estimate is calculated",
      beats: [
        {
          element: '[data-slot="card-description"]',
          at: [0.5, 1.05],
          note: "Each day's estimate uses the average glucose of the 90 days before it. The most recent 30 days count for about half.",
        },
        {
          element: ".text-3xl",
          at: [0.5, 1.3],
          note: "Your latest estimate is 6.5%, from Wednesday, December 23.",
        },
      ],
    },
    {
      card: "Estimated HbA1c",
      focus: [0],
      heading: "Your estimate over time",
      chapter: "See how the estimate changed over time",
      beats: [
        {
          path: [
            [0.25, 0.4],
            [0.55, 0.38],
            [0.85, 0.38],
          ],
          note: "From late September it stays between 6.5% and 6.7%.",
        },
      ],
    },
    {
      card: "Lab results",
      heading: "Add a lab result",
      chapter: "Add an HbA1c result from the lab",
      beats: [
        {
          do: [{ type: "#lab-date", text: "2026-10-10" }],
          note: "To check the estimate, add a lab HbA1c result. First, enter the date of the blood draw.",
        },
        {
          do: [
            { type: "#lab-value", text: "6.8" },
            { type: "#lab-note", text: "GP lab" },
          ],
          note: "Then enter the result in percent, and a note if you want one.",
        },
        {
          do: [{ click: "button", text: "Add lab result" }],
          note: "Select Add lab result. The result goes into your list.",
        },
      ],
    },
    {
      card: "Estimated HbA1c",
      focus: [0],
      heading: "Compare it on the chart",
      chapter: "Compare the lab result with the estimate",
      beats: [
        {
          on: 'polygon[data-testid="lab-marker"]',
          note: "Your lab result shows as a triangle on the chart. On October 10 the lab read 6.8%, and the estimate was 6.6%.",
        },
      ],
    },
  ],
};
