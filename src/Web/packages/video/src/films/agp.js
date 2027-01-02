/** Figures quoted here come from src/fixtures/agp.json; re-capturing means re-reading them. */
const SHEET = '[role="dialog"] button';

export default {
  intro: {
    title: "Ambulatory Glucose Profile",
    line: "Your readings from 14 days, shown as one typical day.",
  },
  watch: {
    title: "How to read the Ambulatory Glucose Profile (AGP)",
    description:
      "Learn to read the AGP chart: the line in the middle, the shaded bands and your time in range. Then see how to change the report from 14 days to 30 days.",
    thumbnail: { scene: 0, beat: 0 },
  },
  scenes: [
    {
      card: "Ambulatory glucose profile",
      heading: "The 24-hour glucose pattern",
      chapter: "Read the median line and the shaded bands",
      beats: [
        {
          at: [0.14, 0.65],
          note: "The blue line is your median: the middle reading at each hour, over 14 days.",
        },
        { at: [0.317, 0.4], note: "Your median is highest at 7am: 178 mg/dL." },
        {
          at: [0.86, 0.3],
          note: "The shaded bands show how much your days differ. At 9pm they are widest: from 73 to 306 mg/dL.",
        },
      ],
    },
    {
      selector: "div.sticky",
      fill: 0.9,
      heading: "Look further back",
      chapter: "Change the report from 14 days to 30 days",
      beats: [
        {
          do: [{ click: 'button[aria-label="Change date range"]' }],
          note: "Is this a real pattern, or two unusual weeks? Open the date range.",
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
      card: "Ambulatory glucose profile",
      heading: "The pattern over 30 days",
      chapter: "Check that the pattern is the same over 30 days",
      beats: [
        {
          at: [0.317, 0.4],
          note: "Over 30 days the shape stays the same: your glucose rises early in the morning. The median is still highest at 7am, at 177 mg/dL.",
        },
      ],
    },
    {
      card: "Time in ranges",
      heading: "Time in range over 30 days",
      chapter: "Compare time in range with its target",
      beats: [
        {
          at: [0.5, 0.82],
          note: "79% of your readings are in range, 70 to 180 mg/dL. The consensus target is 70% or more.",
        },
      ],
    },
  ],
};
