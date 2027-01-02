/**
 * The cards are the bot's own (src/Web/packages/bot/src/cards); the /bg reading comes from
 * src/fixtures/features/alert-simulator.json.
 */
export default {
  intro: {
    title: "Chat bot",
    line: "Your glucose and your alerts, in the chat app your family already uses.",
  },
  watch: {
    title: "How to get glucose alerts in your family chat",
    description:
      "See the Nocturne bot in a chat of a family: it sends an alert for a low, tells everyone who responded, and answers a question about the latest glucose value.",
    thumbnail: { scene: 1, beat: 0 },
  },
  scenes: [
    {
      selector: '[data-film="platforms"]',
      fill: 0.7,
      heading: "Four chat apps",
      chapter: "See which chat apps the bot works in",
      beats: [
        {
          element: "span",
          at: [0.5, 0.5],
          note: "Nocturne's bot works in Discord, Telegram, Slack and WhatsApp. Each person links their chat account with /connect.",
        },
      ],
    },
    {
      selector: '[data-film="alert"]',
      fill: 0.6,
      heading: "An alert in the family chat",
      chapter: "Get an alert for a low in the chat",
      beats: [
        {
          element: ".text-lg + .text-lg",
          at: [0.3, 0.5],
          note: "Send an alert rule to a chat, and everyone in it sees the low as it happens.",
        },
        {
          do: [{ click: "button", text: "Acknowledge" }],
          note: "Anyone in the chat can tap Acknowledge.",
        },
      ],
    },
    {
      selector: '[data-film="chat"]',
      fill: 0.8,
      heading: "Everyone knows",
      chapter: "See who responded, and ask for a reading",
      beats: [
        {
          element: '[data-film="acknowledged"] .text-lg + .text-lg',
          at: [0.4, 0.5],
          note: "The bot tells everyone who dealt with it, so nobody else has to.",
        },
        {
          do: [{ type: "#chat-input", text: "/bg" }, { click: 'button[aria-label="Send"]' }],
          note: "Later, Mum wants to check in. She types /bg.",
        },
      ],
    },
    {
      selector: '[data-film="reading"]',
      fill: 0.6,
      heading: "Ask for the latest",
      chapter: "Read the answer of the bot",
      beats: [
        {
          element: ".grid",
          at: [0.2, 0.6],
          note: "The bot replies with the latest reading, its trend, and how long ago it came in.",
        },
      ],
    },
  ],
};
