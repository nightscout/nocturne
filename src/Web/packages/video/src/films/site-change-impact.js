/**
 * Figures quoted here come from src/fixtures/site-change-impact.json; re-capturing means re-reading
 * them.
 */
const HEADER = "[data-report-root] > div.sticky";

export default {
  intro: {
    title: "Site Change Impact",
    line: "How your glucose moves in the hours around a pump site change.",
  },
  scenes: [
    {
      card: "Glucose pattern around site changes",
      heading: "Glucose around a site change",
      beats: [
        {
          at: [0.34, 0.2],
          note: "The vertical line is the site change. The chart lays your 9 site changes on top of each other.",
        },
        {
          at: [0.41, 0.3],
          note: "After the change your glucose falls. Two hours later, the median is 107 mg/dL.",
        },
      ],
    },
    {
      selector: HEADER,
      heading: "Use more site changes",
      beats: [
        {
          do: [{ click: 'button[aria-label="Change date range"]' }],
          note: "To include more site changes, change the date range.",
        },
        { do: [{ click: "button", text: "90 Days" }], note: "Select 90 Days." },
        { do: [{ click: "button", text: "Apply filters" }], note: "Then select Apply filters." },
      ],
    },
    {
      selector: "div.space-y-4 > div:nth-child(2)",
      heading: "Ninety days of site changes",
      beats: [
        {
          element: "div.gap-x-4.text-sm > div:first-child",
          at: [0.55, 1.5],
          do: [{ click: "div.gap-x-4.text-sm > div:first-child span.font-medium" }],
          note: "Now the report uses 29 site changes from 90 days, one every 3 days.",
        },
      ],
    },
    {
      card: "Glucose pattern around site changes",
      heading: "The pattern over 90 days",
      beats: [
        {
          at: [0.41, 0.3],
          note: "The fall after a change is now slower. Two hours later, the median is 124 mg/dL.",
        },
        {
          element: "dl",
          at: [0.12, 0.85],
          note: "On average, glucose is 155 mg/dL before a change and 141 after. Time in range rises from 71% to 80%.",
        },
      ],
    },
    {
      card: "Understanding this report",
      heading: "What to look for",
      beats: [
        {
          element: ".border-t",
          at: [0.55, 0.8],
          note: "A steady rise before your site changes is a pattern to discuss with your care team.",
        },
      ],
    },
  ],
};
