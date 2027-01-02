/**
 * Figures quoted here come from src/fixtures/insulin-delivery.json; re-capturing means re-reading
 * them.
 */
const SHEET = '[role="dialog"] button';
const STRIP = 'div[data-slot="card"]:has(> dl)';
const FIGURE = (n) => `dl > div:nth-child(${n})`;

export default {
  intro: { title: "Insulin Delivery", line: "Your basal and bolus insulin, over 30 days." },
  watch: {
    title: "How to see your basal and bolus insulin day by day",
    description:
      "See how much basal and bolus insulin you take each day, and the time of day that gets the most. Then compare the last 7 days with all of the last 30 days.",
    thumbnail: { scene: 0, beat: 0 },
  },
  scenes: [
    {
      card: "Daily basal/bolus breakdown",
      heading: "Insulin, day by day",
      chapter: "Read basal and bolus insulin for each day",
      beats: [
        {
          at: [0.2, 0.6],
          note: "Each bar is one day. The lower part of the bar is basal insulin. The upper part is bolus insulin.",
        },
        {
          path: [
            [0.2, 0.6],
            [0.85, 0.6],
          ],
          note: "Over 30 days, the average is 44.6 units a day: 56% basal and 44% bolus.",
        },
      ],
    },
    {
      card: "Hourly insulin delivery",
      heading: "Insulin by hour of the day",
      chapter: "See the time of day that gets the most insulin",
      beats: [
        {
          element: FIGURE(3),
          at: [0.12, 0.6],
          note: "This card splits your insulin by time of day. Evening and night get the most: 17.5 units, 39% of the day.",
        },
      ],
    },
    {
      selector: "div.sticky",
      fill: 0.9,
      heading: "Compare the latest week",
      chapter: "Change the report from 30 days to 7 days",
      beats: [
        {
          do: [{ click: 'button[aria-label="Change date range"]' }],
          note: "Is your last week like the rest of the month? Open the date range.",
        },
        {
          do: [{ click: SHEET, text: "7 Days" }],
          note: "Select 7 Days. The calendar marks the days it covers.",
        },
        {
          do: [{ click: SHEET, text: "Apply filters" }],
          note: "Then select Apply filters. The report loads again for those 7 days.",
        },
      ],
    },
    {
      selector: STRIP,
      fill: 0.96,
      heading: "The last 7 days",
      chapter: "Compare the last 7 days with the 30 days",
      beats: [
        {
          element: FIGURE(1),
          note: "In the last 7 days your total daily dose is 45.4 units, against 44.6 over 30 days. The split is 53% basal and 47% bolus.",
        },
      ],
    },
  ],
};
