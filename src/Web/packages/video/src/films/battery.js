/** Figures quoted here come from src/fixtures/battery.json; re-capturing means re-reading them. */
const HEADER = "[data-report-root] > div.sticky";

export default {
  intro: { title: "Battery", line: "How the batteries of your devices charge and run down." },
  watch: {
    title: "How to check the batteries of your pump and phone",
    description:
      "See how full the battery of each device is, how often it charges and how long a charge lasts. Then look back over 30 days to see how low each battery went.",
    thumbnail: { scene: 0, beat: 1 },
  },
  scenes: [
    {
      card: "Trio",
      heading: "One card for each device",
      chapter: "See the battery level and the charges of one device",
      beats: [
        {
          element: '[data-slot="badge"]',
          at: [0.3, 1.4],
          note: "Each device that sends status reports gets a card. The Trio battery is at 61% now.",
        },
        {
          element: '[data-slot="card-content"] > :nth-child(5)',
          at: [0.3, 0.55],
          note: "In the last 7 days it charged 6 times. After each charge, the battery lasted 16h 30m.",
        },
      ],
    },
    {
      selector: HEADER,
      heading: "Look further back",
      chapter: "Change the report from 7 days to 30 days",
      beats: [
        {
          do: [{ click: 'button[aria-label="Change date range"]' }],
          note: "One week shows only a few charges. To see more, change the date range.",
        },
        { do: [{ click: "button", text: "30 Days" }], note: "Select 30 Days." },
        { do: [{ click: "button", text: "Apply filters" }], note: "Then select Apply filters." },
      ],
    },
    {
      card: "Trio",
      heading: "Thirty days of charging",
      chapter: "See how often the device charged in 30 days",
      beats: [
        {
          element: '[data-slot="card-content"] > :nth-child(5)',
          at: [0.3, 0.55],
          note: "Over 30 days the Trio battery charged 29 times, about once a day. Each charge lasted 16h 30m.",
        },
      ],
    },
    {
      card: "Trio/pump",
      heading: "What the longer range shows",
      chapter: "See how low the pump battery went",
      beats: [
        {
          element: '[data-slot="card-content"] > :nth-child(3)',
          at: [0.9, 0.5],
          note: "The pump battery went as low as 7% in these 30 days.",
        },
        {
          element: '[data-slot="card-content"] > :nth-child(7)',
          at: [0.35, 0.92],
          note: "It was below 30% for 19.5% of the time. In the last 7 days alone, it never went below 65%.",
        },
      ],
    },
  ],
};
