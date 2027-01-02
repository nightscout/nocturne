/**
 * Figures quoted here come from src/fixtures/glucose-distribution.json; re-capturing means
 * re-reading them.
 */
export default {
  intro: { title: "Glucose Distribution", line: "How your time divides across glucose ranges." },
  watch: {
    title: "How to see your time in each glucose range",
    description:
      "See how your time divides between low, in range and high, with or without the tight range from 70 to 140 mg/dL. Then find the hours of the day that are hard.",
    thumbnail: { scene: 0, beat: 0 },
  },
  scenes: [
    {
      card: "Distribution chart",
      heading: "Time in each range",
      chapter: "See how much time is in each glucose range",
      beats: [
        {
          at: [0.71, 0.5],
          note: "This ring shows how your time divides across glucose ranges. The green part is the tight range, 70 to 140 mg/dL: 59% of your time.",
        },
        {
          at: [0.25, 0.42],
          note: "The teal part is the rest of the target range, 140 to 180 mg/dL: 21% of your time.",
        },
        {
          do: [{ click: "button", text: "Hide tight range" }],
          note: "To see the whole target range as one part, select Hide tight range.",
        },
        {
          at: [0.71, 0.5],
          note: "Now one part shows all your time from 70 to 180 mg/dL: 80%. The consensus target is 70% or more.",
        },
      ],
    },
    {
      card: "Hourly distribution",
      heading: "Range by hour of the day",
      chapter: "Find the hours that are easy and the hours that are hard",
      beats: [
        {
          path: [
            [0.06, 0.68],
            [0.18, 0.68],
          ],
          note: "Each column is one hour of the day, split by range. From 1am to 4am, almost all of your time is in range.",
        },
        {
          at: [0.335, 0.3],
          note: "7am is your hardest hour. 38% of it is from 180 to 250 mg/dL, and 7% is above 250.",
        },
      ],
    },
  ],
};
