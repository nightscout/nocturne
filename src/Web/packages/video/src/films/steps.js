/** Figures quoted here come from src/fixtures/steps.json; re-capturing means re-reading them. */
export default {
  intro: {
    title: "Step Count",
    line: "Your steps through each day, with your glucose on the same line.",
  },
  watch: {
    title: "How to see your steps and glucose together",
    description:
      "See how many steps you take on an average day. Then read your steps and your glucose on one line for an active day, and go back a week to see a day like it.",
    thumbnail: { scene: 1, beat: 0 },
  },
  scenes: [
    {
      selector: 'div[data-slot="card"]:has(dl)',
      heading: "Your steps in numbers",
      chapter: "See the steps of 14 days in numbers",
      beats: [
        {
          element: "dl > div:nth-child(2)",
          note: "You took 122,918 steps in these 14 days: 8,780 on an average day.",
        },
      ],
    },
    {
      card: "Step count actogram",
      focus: [9, 10, 11],
      heading: "An active day",
      chapter: "Read steps and glucose through an active day",
      beats: [
        {
          chart: 10,
          at: [0.2931, 0.3],
          note: "Each row is one day. On Dec 13 you took 14,438 steps. The line is your glucose: it peaks at 204 mg/dL at 2 PM.",
        },
        { chart: 10, at: [0.3651, 0.85], note: "By 5:30 PM it falls to 66 mg/dL, below range." },
        {
          chart: 10,
          at: [0.3917, 0.85],
          note: "Each grey bar is the steps in a short time. At 6:48 PM a walk adds 4,342 steps, and your glucose is back in range.",
        },
      ],
    },
    {
      card: "Step count actogram",
      heading: "Go back a week",
      chapter: "Show the week before",
      beats: [
        {
          do: [{ click: 'button[aria-label="Older week"]' }],
          note: "The arrows move the rows a week at a time. The down arrow shows the week before.",
        },
      ],
    },
    {
      card: "Step count actogram",
      focus: [9, 10, 11],
      heading: "The Sunday before",
      chapter: "Read the same day one week earlier",
      beats: [
        {
          chart: 10,
          at: [0.3618, 0.85],
          note: "One week before, Dec 6 has 14,036 steps. Again a long walk comes late in the day: 3,662 steps at 5:22 PM.",
        },
      ],
    },
  ],
};
