import type manifest from "@nocturne/screenshots/manifest.json";
import type { Component } from "svelte";
import type { SharedGuideId } from "../install/guide-ids.js";
import type { AppPath } from "./app-screens.js";
import type { Connection } from "./progress.js";

type ScreenshotId = keyof typeof manifest;

/**
 * The questions, in the order the guide shows them. "Set up alerts" asks `chat`, after a test
 * alert.
 */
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
  "viewer",
  "displays",
  "people",
  "more",
  "chat",
  "hosting",
  "server",
] as const;
export type QuestionId = (typeof QUESTION_IDS)[number];

/** The parts a person counts; a follow-up question stays in the topic that raised it. */
export type TopicId =
  | "who"
  | "start"
  | "glucose"
  | "insulin"
  | "places"
  | "people"
  | "more"
  | "hosting";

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
  /** The cost, the time, what can delay it, and the work after it. */
  readonly facts?: readonly string[];
  /** Other words a person can search for. */
  readonly search?: string;
  /** Selected alone: it clears the other answers of a question with several. */
  readonly alone?: boolean;
  /** The heading this option goes below, in a question that has groups. */
  readonly group?: string;
}

export interface Question {
  readonly id: QuestionId;
  /** Missing for a question that a part of the plan asks. */
  readonly topic?: TopicId;
  readonly title: string;
  readonly lead?: string;
  readonly several?: boolean;
  readonly options: readonly Option[];
  /**
   * Apps that do not fit the phone of an earlier answer. A search finds them, and nobody can select
   * them.
   */
  readonly otherPhone?: readonly Option[];
  /** Shown for "I'm not sure": how to find the answer, and what the guide does without it. */
  readonly help: readonly string[];
}

export interface PictureNode extends Look {
  readonly id: string;
  readonly title: string;
  readonly detail?: string;
  /** A place that a later question fills. */
  readonly empty?: boolean;
  /** A person enters its values, or nothing gets them, so it sends no data. */
  readonly silent?: boolean;
  /** Its data has no way to Nocturne, so no line joins it. */
  readonly apart?: boolean;
  /** The parts whose data gets to Nocturne through this one. Only the first of a row has some. */
  readonly behind?: readonly PictureNode[];
  /** Its line is solid when each of these is connected. */
  readonly needs?: readonly Connection[];
}

export interface SetupPictureModel {
  readonly sends: readonly PictureNode[];
  readonly shows: readonly PictureNode[];
}

/**
 * Whose hands a step needs: this phone or computer, the phone of the person who has the diabetes, a
 * phone or screen that shows glucose, the screen beside the bed, a computer, the server, or each
 * device that has alarms, which can be a receiver or a pump and not a phone.
 */
export type Device = "here" | "wearer" | "viewer" | "bedside" | "computer" | "server" | "alarms";

/**
 * The screenshots that a step can show. Each shows one card or dialog, and none has a glucose
 * number: the number on a page of the app, or in its sidebar, can be taken for the person's own
 * reading.
 */
export const STEP_SCREENSHOTS = [
  "connections-add-cloud",
  "connector-dexcom-credentials",
  "connector-dexcom-enabled",
  "api-token-sugarmate",
  "api-token-sugarpixel",
  "api-token-nightwatch",
  "api-token-loopfollow",
  "alert-rule-channels",
  "sharing-invite-card",
  "sharing-guest-links",
  "sharing-public-link-new",
] as const satisfies readonly ScreenshotId[];
type StepScreenshot = (typeof STEP_SCREENSHOTS)[number];

/** A picture of the screen, or a drawing of a reading. The drawing has no digits. */
export type Picture =
  | {
      readonly kind: "screenshot";
      readonly id: StepScreenshot;
      /** It shows what comes after the button of the step, so it stands below that button. */
      readonly opened?: boolean;
    }
  | { readonly kind: "reading" };

export type DocsPath = `/docs/${string}`;

/** `path` is on the person's own Nocturne. `href` is a page of the docs or of another site. */
export type StepAction =
  | {
      readonly label: string;
      readonly path: AppPath;
      /** Nocturne's first-run setup: its first visit, or the way back to it. */
      readonly setup?: "start" | "go-on";
    }
  | { readonly label: string; readonly href: DocsPath | `https://${string}` };

/** One of two ways to do the same thing. The screen shows them side by side. */
export interface Way {
  readonly title: string;
  readonly body: readonly string[];
  readonly action?: StepAction;
}

/** A question of the guide whose answer adds what the step needs. */
export interface QuestionAction {
  readonly label: string;
  readonly question: QuestionId;
}

export interface Fix {
  readonly problem: string;
  readonly fix: string;
  readonly action?: { readonly label: string; readonly path: AppPath } | QuestionAction;
}

/** What the screen of a step says. The plan decides which steps there are, and in what order. */
export interface StepText {
  /** One instruction. */
  readonly title: string;
  /** What a person must know to do it. */
  readonly body: readonly string[];
  /** The part of the text that the printed page has too, which else leaves it out. */
  readonly onPaper?: readonly string[];
  /** The access of the token that the step makes, as a list between two parts of the text. */
  readonly access?: {
    readonly lead: string;
    readonly rows: readonly { readonly permission: string; readonly level: string }[];
    readonly then: readonly string[];
  };
  readonly device: Device;
  readonly picture?: Picture;
  /** The step uses the address of the person's site, so the screen shows it, or asks for it. */
  readonly site?: true;
  /** What to paste in another app. */
  readonly copies?: { readonly label: string; readonly text: string };
  /** Who asks what is in `asked`. Missing for Nocturne. */
  readonly askedBy?: string;
  /** For a setup in another app: what it asks, in order, with the answer to give there. */
  readonly asked?: readonly {
    readonly asks: string;
    readonly answer: string;
    /** What a person cannot undo. The screen shows it in bold. */
    readonly permanent?: string;
  }[];
  readonly action?: StepAction;
  readonly needs?: QuestionAction;
  /** In place of one action. */
  readonly ways?: readonly Way[];
  /** The section of an installation guide that the screen shows. */
  readonly install?: {
    readonly guide: SharedGuideId;
    readonly section: string;
    /** The screen has the field for the domain, or needs the domain that a person entered. */
    readonly domain?: "asks" | "needs";
  };
  /** Follows "When it works, you see". */
  readonly sees: string;
  /** What stays true when it goes wrong, for a step that changes a setup that works. */
  readonly calm?: string;
  readonly fixes: readonly Fix[];
  /** For a long step: the help asks first where the person stopped. */
  readonly stops?: readonly { readonly where: string; readonly fixes: readonly Fix[] }[];
}
