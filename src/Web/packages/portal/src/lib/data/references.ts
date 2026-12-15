export interface Reference {
  /** Surnames in citation order: every author for one or two, the first for more. */
  authors: readonly [string, ...string[]];
  /** True when the paper has more authors than the ones named. */
  moreAuthors: boolean;
  year: number;
  title: string;
  journal: string;
  volume: string;
  issue: string;
  pages: string;
  doi: string;
}

/** The bibliography of the report docs, by `<first author surname><year>`. */
export const REFERENCES = {
  battelino2019: {
    authors: ["Battelino"],
    moreAuthors: true,
    year: 2019,
    title:
      "Clinical Targets for Continuous Glucose Monitoring Data Interpretation: Recommendations From the International Consensus on Time in Range",
    journal: "Diabetes Care",
    volume: "42",
    issue: "8",
    pages: "1593-1603",
    doi: "10.2337/dci19-0028",
  },
  battelino2023: {
    authors: ["Battelino"],
    moreAuthors: true,
    year: 2023,
    title:
      "Continuous glucose monitoring and metrics for clinical trials: an international consensus statement",
    journal: "The Lancet Diabetes & Endocrinology",
    volume: "11",
    issue: "1",
    pages: "42-57",
    doi: "10.1016/S2213-8587(22)00319-9",
  },
  bergenstal2013: {
    authors: ["Bergenstal"],
    moreAuthors: true,
    year: 2013,
    title:
      "Recommendations for Standardizing Glucose Reporting and Analysis to Optimize Clinical Decision Making in Diabetes: The Ambulatory Glucose Profile",
    journal: "Journal of Diabetes Science and Technology",
    volume: "7",
    issue: "2",
    pages: "562-578",
    doi: "10.1177/193229681300700234",
  },
  bergenstal2018: {
    authors: ["Bergenstal"],
    moreAuthors: true,
    year: 2018,
    title:
      "Glucose Management Indicator (GMI): A New Term for Estimating A1C From Continuous Glucose Monitoring",
    journal: "Diabetes Care",
    volume: "41",
    issue: "11",
    pages: "2275-2280",
    doi: "10.2337/dc18-1581",
  },
  klonoff2023: {
    authors: ["Klonoff"],
    moreAuthors: true,
    year: 2023,
    title:
      "A Glycemia Risk Index (GRI) of Hypoglycemia and Hyperglycemia for Continuous Glucose Monitoring Validated by Clinician Ratings",
    journal: "Journal of Diabetes Science and Technology",
    volume: "17",
    issue: "5",
    pages: "1226-1242",
    doi: "10.1177/19322968221085273",
  },
  nathan2008: {
    authors: ["Nathan"],
    moreAuthors: true,
    year: 2008,
    title: "Translating the A1C Assay Into Estimated Average Glucose Values",
    journal: "Diabetes Care",
    volume: "31",
    issue: "8",
    pages: "1473-1478",
    doi: "10.2337/dc08-0545",
  },
  ohayon2004: {
    authors: ["Ohayon"],
    moreAuthors: true,
    year: 2004,
    title:
      "Meta-Analysis of Quantitative Sleep Parameters From Childhood to Old Age in Healthy Individuals: Developing Normative Sleep Values Across the Human Lifespan",
    journal: "Sleep",
    volume: "27",
    issue: "7",
    pages: "1255-1273",
    doi: "10.1093/sleep/27.7.1255",
  },
} as const satisfies Record<string, Reference>;

export type ReferenceId = keyof typeof REFERENCES;
