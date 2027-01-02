/**
 * Figures quoted here come from src/fixtures/day-in-review.json; re-capturing means re-reading
 * them.
 */
const APS = '[data-slot="card-content"] > .grid';

export default {
  intro: {
    title: "Day in Review",
    line: "One day in detail: glucose, insulin, carbs and each decision of your pump.",
  },
  watch: {
    title: "How to look at one day in detail",
    description:
      "Go through one day: the glucose readings, the meals, the insulin and what the pump decided at each moment. Then use the arrow to go back to the day before.",
    thumbnail: { scene: 1, beat: 0 },
  },
  scenes: [
    {
      selector: '[class*="@4xl:grid-cols-3"]',
      heading: "The day in numbers",
      chapter: "See the main numbers of the day",
      beats: [
        {
          chart: 0,
          at: [0.35, 0.5],
          note: "92% of the day's readings are in range, and only 1% are low.",
        },
      ],
    },
    {
      card: "Blood glucose",
      focus: [0],
      fill: 0.98,
      heading: "Wednesday's glucose",
      chapter: "Follow the glucose line through the morning",
      beats: [
        {
          at: [0.311, 0.18],
          note: "Your glucose rises early in the morning. At 7:15am it is 187 mg/dL, near the highest point of the day.",
        },
      ],
    },
    {
      selector: '[class="space-y-6 print:hidden"]',
      heading: "Step through the day",
      chapter: "Move through the day to see what the pump decided",
      beats: [
        {
          element: APS,
          at: [0.822, 0.22],
          note: "The card shows the last decision of the pump, at 3:25pm. It forecast 76 mg/dL.",
        },
        {
          do: [{ click: 'button[title^="Go to start"]' }],
          note: "Move the scrubber to any moment. Here, back to the start of the day.",
        },
        {
          element: APS,
          at: [0.562, 0.85],
          note: "At midnight your glucose was 100 mg/dL. The pump forecast 100 and set 0.85U/hr.",
        },
      ],
    },
    {
      selector: '[class*="@4xl:grid-cols-3"]',
      heading: "Another day",
      chapter: "Go back to the day before",
      beats: [
        {
          do: [{ click: "button:has(.lucide-chevron-left)" }],
          note: "To see another day, step back with the arrow.",
        },
        {
          chart: 0,
          at: [0.35, 0.5],
          note: "On Tuesday, 68% of your readings were in range, and 8% were very high.",
        },
      ],
    },
  ],
};
