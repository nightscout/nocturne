/**
 * Figures quoted here come from src/fixtures/basal-analysis.json; re-capturing means re-reading
 * them.
 */
const SHEET = '[role="dialog"] button';
const STRIP = 'div[data-slot="card"]:has(> dl)';
const FIGURE = (n) => `dl > div:nth-child(${n})`;

export default {
  intro: {
    title: "Basal Rate Analysis",
    line: "How your background insulin changes through the day.",
  },
  watch: {
    title: "How to see when your basal insulin changes",
    description:
      "See how much background insulin you get at each hour of the day, and how often your loop raises or lowers it. Then look at the last 7 days by themselves.",
    thumbnail: { scene: 0, beat: 1 },
  },
  scenes: [
    {
      card: "Basal rate percentile chart",
      heading: "Basal rate by hour",
      chapter: "Read the basal rate for each hour of the day",
      beats: [
        {
          at: [0.44, 0.53],
          note: "The line is your median basal rate at each hour. From 9am to 9pm it stays between 1.0 and 1.1 U/hr.",
        },
        {
          at: [0.315, 0.45],
          note: "At 7am the median is highest, at 1.55 U/hr: at this hour your loop often raises your basal.",
        },
        {
          path: [
            [0.69, 0.5],
            [0.9, 0.5],
          ],
          note: "Where the shaded bands are wide, the delivered rate changed more. At 8pm it went from 0.4 to 2.0 U/hr.",
        },
      ],
    },
    {
      selector: STRIP,
      fill: 0.96,
      heading: "How often your loop changes it",
      chapter: "See how often the loop raised and lowered the basal rate",
      beats: [
        {
          element: FIGURE(4),
          note: "Over 14 days, your loop raised your basal 234 times and lowered it 112 times.",
        },
      ],
    },
    {
      selector: "div.sticky",
      fill: 0.9,
      heading: "Only the latest week",
      chapter: "Change the report to the last 7 days",
      beats: [
        {
          do: [{ click: 'button[aria-label="Change date range"]' }],
          note: "Is this still true now? Open the date range at the top of the report.",
        },
        {
          do: [{ click: SHEET, text: "7 Days" }],
          note: "Select 7 Days to look at the latest week only.",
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
      chapter: "Compare the last 7 days with all 14 days",
      beats: [
        {
          element: FIGURE(4),
          note: "In the last 7 days: 108 times higher and 47 times lower. Your loop still raises your basal about twice as often.",
        },
      ],
    },
  ],
};
