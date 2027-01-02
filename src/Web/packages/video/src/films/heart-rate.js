/** Figures quoted here come from src/fixtures/heart-rate.json; re-capturing means re-reading them. */
export default {
  intro: {
    title: "Heart Rate",
    line: "Your heart rate through each day, with your glucose on the same line.",
  },
  watch: {
    title: "How to see heart rate and glucose together",
    description:
      "See your average and resting heart rate, then read your heart rate and your glucose on one line for each day. Go back a week to compare the same hour again.",
    thumbnail: { scene: 1, beat: 1 },
  },
  scenes: [
    {
      selector: 'div[data-slot="card"]:has(dl)',
      heading: "Your heart rate in numbers",
      chapter: "See the average and the resting heart rate",
      beats: [
        {
          element: "dl > div:nth-child(1)",
          note: "Your average heart rate over these 14 days is 67 bpm.",
        },
        {
          element: "dl > div:nth-child(2)",
          note: "Your resting estimate is 53 bpm. Only one reading in ten is lower.",
        },
      ],
    },
    {
      card: "Heart rate actogram",
      focus: [9, 10, 11],
      heading: "One row for each day",
      chapter: "Read heart rate and glucose through one day",
      beats: [
        {
          chart: 10,
          at: [0.0625, 0.8],
          note: "The orange dots are your heart rate. At night it stays low: 53 bpm at 3 AM on Dec 13.",
        },
        {
          chart: 10,
          at: [0.3698, 0.12],
          note: "At 5:45 PM it climbs to 147 bpm, your highest. Your glucose is in range, at 83 mg/dL.",
        },
      ],
    },
    {
      card: "Heart rate actogram",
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
      card: "Heart rate actogram",
      focus: [9, 10, 11],
      heading: "The same hour, a week before",
      chapter: "Compare the same hour one week earlier",
      beats: [
        {
          chart: 10,
          at: [0.3611, 0.15],
          note: "Now Dec 6 sits where Dec 13 was. A week before, your heart rate climbs to 147 bpm at almost the same time.",
        },
      ],
    },
  ],
};
