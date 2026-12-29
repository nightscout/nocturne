import type { Component } from "svelte";

/** The questions, in the order the guide shows them. */
export const QUESTION_IDS = [
  "who",
  "start",
  "glucose",
  "phone",
  "insulin",
  "pump",
  "runner",
  "places",
  "displays",
  "people",
  "hosting",
  "server",
] as const;
export type QuestionId = (typeof QUESTION_IDS)[number];

/** The parts a person counts; a follow-up question stays in the topic that raised it. */
export type TopicId = "who" | "start" | "glucose" | "insulin" | "places" | "people" | "hosting";

export interface Option {
  id: string;
  title: string;
  description?: string;
  /** File name under static/logos. */
  logo?: string;
  icon?: Component;
  /** Other words a person can search for. */
  search?: string;
  /** Selected alone: it clears the other answers of a question with several. */
  alone?: boolean;
  /** The heading this option goes below, in a question that has groups. */
  group?: string;
}

export interface Question {
  id: QuestionId;
  topic: TopicId;
  title: string;
  lead?: string;
  several?: boolean;
  options: Option[];
  /** Shown for "I'm not sure": how to find the answer, and what the guide does without it. */
  help: string[];
}

/** Whose hands a step needs, so the steps on one device can stay together. */
export type Device = "here" | "wearer" | "viewer" | "follower" | "bedside" | "server";

export type Picture =
  /** `result` is a picture of what the person sees afterwards, not of where to do the step. */
  | { kind: "screenshot"; id: string; result?: boolean }
  /** A drawing of a reading without digits, so nobody takes it for a real one. */
  | { kind: "reading" }
  /** A drawing of the way to a setting in an app that Nocturne has no picture of. */
  | { kind: "path"; app: string; path: string[]; fields?: { label: string; value: string }[] };

export type CommunityId = "nocturne" | "loop" | "trio" | "aaps";

/** A screen of the person's Nocturne, or a page on another site. */
export type StepAction = { label: string; path: string } | { label: string; href: string };

export interface Fix {
  problem: string;
  fix: string;
  action?: { label: string; path: string };
}

export interface Step {
  /**
   * Contains the product, so a finished step of one product does not finish the same step of
   * another.
   */
  id: string;
  title: string;
  body: string[];
  device: Device;
  picture?: Picture;
  command?: string;
  /** The command contains the domain, so it does not show before the person gives one. */
  commandHasDomain?: boolean;
  /** What another screen asks, in order, with the answer to choose there. */
  asked?: { asks: string; answer: string }[];
  /** Shows the field for the person's site address. */
  address?: boolean;
  /** The main button. */
  action?: StepAction;
  sees: string;
  /** The person who still looks at Nightscout moves before this step. */
  viewers?: { app: string };
  /** What is still true when this step goes wrong. Only for a step that changes a working setup. */
  calm?: string;
  fixes: Fix[];
  /** For a long step: the help asks first where the person stopped. */
  stops?: { where: string; fixes: Fix[] }[];
  /** The first line of the body is a warning that the printed page keeps. */
  printsWarning?: boolean;
  community: CommunityId;
}

export interface Chapter {
  id: string;
  title: string;
  /** What is true when the chapter is finished; the heading of the screen that says so. */
  result: string;
  needs: string[];
  steps: Step[];
  /** Sample minutes, from and to. */
  minutes: [number, number];
  optional?: boolean;
  /** Glucose shows in Nocturne when this chapter is finished. */
  glucose?: boolean;
  /** Said with the result on the screen for the first glucose. */
  note?: string;
  /** The next chapter follows at once: there is no good place to stop between the two. */
  flows?: boolean;
  /** Read before the person starts this chapter. */
  warning?: string;
  /** The nodes of the picture that this chapter prepares. */
  readies?: string[];
  /** The nodes of the picture that this chapter connects. */
  connects: string[];
}

export interface PictureNode {
  id: string;
  title: string;
  detail?: string;
  logo?: string;
  icon?: Component;
  /** An empty place that a later question fills. */
  empty?: boolean;
}

export interface SetupPictureModel {
  /** Reach Nocturne through the first node of `sends`. */
  through: PictureNode[];
  sends: PictureNode[];
  shows: PictureNode[];
}

export interface Plan {
  chapters: Chapter[];
  covered: { title: string; reason: string; logo?: string }[];
  /** Selections that have no way into Nocturne yet. */
  notYet: { title: string; reason: string; logo?: string }[];
}
