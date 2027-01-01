/**
 * Tracker ages quoted here come from src/fixtures/features/trackers.json; re-capturing means
 * re-reading them.
 */
const TABS = '[role="tablist"]';

export default {
  intro: { title: "Trackers", line: "Set up the reminders for your site, sensor and reservoir." },
  watch: {
    title: "How to set a reminder to change your infusion site",
    description:
      "See how much time your infusion site has left and set how long a site lasts. Then add a reminder that comes 6 hours before the end, and choose what it says.",
    thumbnail: { scene: 0, beat: 0 },
  },
  scenes: [
    {
      card: "Active trackers",
      heading: "What you are wearing now",
      chapter: "See how much time an infusion site has left",
      beats: [
        {
          element: '[data-slot="card-content"]',
          at: [0.05, 0.13],
          note: "Each tracker counts down to when something is due. This infusion site has 5 hours left.",
        },
      ],
    },
    {
      selector: TABS,
      fill: 0.6,
      heading: "How long it lasts",
      chapter: "Set how long an infusion site lasts",
      beats: [
        {
          do: [
            { click: '[role="tab"][data-value="definitions"]' },
            { click: '[data-testid="tracker-definition-edit"][aria-label*="Infusion Site"]' },
          ],
          note: "To set one up, open its definition.",
        },
        {
          do: [{ type: "#lifespan", text: "72" }],
          note: "An infusion site lasts 72 hours. It restarts on its own when your pump reports a site change.",
        },
      ],
    },
    {
      selector: TABS,
      fill: 0.6,
      heading: "When it reminds you",
      chapter: "Add a reminder 6 hours before the end",
      beats: [
        {
          do: [{ click: '[data-testid="tracker-thresholds"] button' }],
          note: "Add a reminder. Each one has a level and a time.",
        },
        {
          do: [{ click: "#threshold-level-0" }, { click: '[role="option"][data-value="Warn"]' }],
          note: "Make it a warning.",
        },
        {
          do: [
            { type: "#threshold-amount-0", text: "6" },
            { click: '[data-testid="threshold-unit-0"]' },
            { click: '[role="option"][data-value="hours"]' },
          ],
          note: "Then set the time. Type 6, and change the unit to hours.",
        },
        {
          do: [
            { click: '[data-testid="threshold-side-0"]' },
            { click: '[role="option"][data-value="before"]' },
          ],
          note: "Count from the end: 6 hours before it ends.",
        },
        {
          do: [{ type: "#threshold-message-0", text: "Change your site tonight" }],
          note: "Write what the reminder says.",
        },
        {
          do: [{ click: '[data-testid="tracker-editor"] button[type="submit"]' }],
          note: "Save it. When the time comes, the reminder arrives as a notification.",
        },
      ],
    },
  ],
};
