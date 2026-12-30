import type { Component } from "svelte";

/** The questions, in the order the guide shows them. */
export const QUESTION_IDS = [
  "who",
  "start",
  "glucose",
  "phone",
  "app",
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

/** What a person selected, by question. An answer that does not apply now is kept, and not used. */
export type Answers = Partial<Record<QuestionId, string[]>>;

/** How a thing looks in a card and in the picture. */
export interface Look {
  /** The name of a logo, for `resolveLogoSrc` of the app. */
  readonly logo?: string;
  readonly icon?: Component;
}

export interface Option extends Look {
  readonly id: string;
  readonly title: string;
  readonly description?: string;
  /** Other words a person can search for. */
  readonly search?: string;
  /** Selected alone: it clears the other answers of a question with several. */
  readonly alone?: boolean;
  /** The heading this option goes below, in a question that has groups. */
  readonly group?: string;
}

export interface Question {
  readonly id: QuestionId;
  readonly topic: TopicId;
  readonly title: string;
  readonly lead?: string;
  readonly several?: boolean;
  readonly options: readonly Option[];
  /** Shown for "I'm not sure": how to find the answer, and what the guide does without it. */
  readonly help: readonly string[];
}

export interface PictureNode extends Look {
  readonly id: string;
  readonly title: string;
  readonly detail?: string;
  /** A place that a later question fills. */
  readonly empty?: boolean;
}

export interface SetupPictureModel {
  /** Reach Nocturne through the first node of `sends`. */
  readonly through: readonly PictureNode[];
  readonly sends: readonly PictureNode[];
  readonly shows: readonly PictureNode[];
}
