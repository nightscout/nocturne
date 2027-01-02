/** Figures quoted here come from src/fixtures/idp.json; re-capturing means re-reading them. */
const SHEET = '[role="dialog"] button';

export default {
  intro: { title: "Insulin Dosing Profile", line: "Your insulin and your glucose, side by side." },
  watch: {
    title: "How to read the Insulin Dosing Profile",
    description:
      "See your glucose, your insulin and your Glycemia Risk Index score in one report. Learn what the score means, and how to set the period before a clinic visit.",
    thumbnail: { scene: 1, beat: 0 },
  },
  scenes: [
    {
      card: "Glycemia Risk Index",
      heading: "Glycemia Risk Index",
      chapter: "What the Glycemia Risk Index score means",
      beats: [
        {
          on: "circle.fill-foreground",
          note: "The Glycemia Risk Index puts the risk of lows and highs into one number, from 0 to 100. A lower score is better.",
        },
        {
          on: "circle.fill-foreground",
          note: "The dot shows where your lows and highs put you. Over 14 days your score is 23, in Zone B: 21 to 40.",
        },
      ],
    },
    {
      card: "Glucose pattern",
      focus: [1, 2],
      heading: "Your boluses",
      chapter: "See the hours with the most boluses",
      beats: [
        {
          chart: 2,
          at: [0.27, 0.5],
          note: "Under your glucose pattern and basal rate, this chart shows how many boluses you give in each hour. Most come at 6am, 10am and 1pm: about 0.6 a day in each of these hours.",
        },
      ],
    },
    {
      selector: "div.sticky",
      fill: 0.9,
      heading: "Ready for a clinic visit",
      chapter: "Set the period for a clinic visit",
      beats: [
        {
          do: [{ click: 'button[aria-label="Change date range"]' }],
          note: "Before a clinic visit, set the period your care team asks for. Open the date range.",
        },
        {
          do: [{ click: SHEET, text: "30 Days" }],
          note: "Select 30 Days. The calendar marks the days it covers.",
        },
        {
          do: [{ click: SHEET, text: "Apply filters" }],
          note: "Then select Apply filters. The whole report loads again for 30 days.",
        },
      ],
    },
    {
      card: "Glycemia Risk Index",
      heading: "Thirty days",
      chapter: "See the score over 30 days",
      beats: [
        {
          on: "circle.fill-foreground",
          note: "Over 30 days your score is 24. It is still in Zone B, with highs as the larger part of your risk.",
        },
      ],
    },
  ],
};
