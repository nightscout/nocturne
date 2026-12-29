import { z } from "zod";
import { docsSite } from "#lib/components/docs/site/site.svelte.js";
import { hosting } from "#lib/components/docs/hosting/hosting.svelte.js";
import { buildPicture, buildPlan, type PlanInput } from "./plan.svelte.js";
import { QUESTION_IDS, type Chapter, type QuestionId, type Step, type TopicId } from "./types.js";

// @wc-ignore
const STORAGE_KEY = "nocturne-docs:setup-guide";
const KEEP_MS = 90 * 24 * 60 * 60 * 1000;

const Saved = z.object({
  answers: z.partialRecord(z.enum(QUESTION_IDS), z.array(z.string())),
  open: z.array(z.enum(QUESTION_IDS)),
  name: z.string(),
  done: z.array(z.string()),
  aside: z.array(z.string()).default([]),
  mapped: z.boolean(),
  savedAt: z.number(),
});
export type SavedGuide = Omit<z.infer<typeof Saved>, "savedAt">;

const EMPTY: SavedGuide = { answers: {}, open: [], name: "", done: [], aside: [], mapped: false };

export interface StepPlace {
  chapter: Chapter;
  step: Step;
  index: number;
}

type Answers = SavedGuide["answers"];

/** The follow-ups depend on an earlier answer; an answer that stops to apply is kept, not used. */
function applies(id: QuestionId, answers: Answers): boolean {
  const chose = (question: QuestionId, option: string) =>
    (answers[question] ?? []).includes(option);
  switch (id) {
    case "phone":
      return !chose("glucose", "meter");
    case "pump":
    case "runner":
      return chose("insulin", "pump");
    case "displays":
      return chose("places", "phone") || chose("places", "bed");
    case "hosting":
      return !chose("start", "nocturne");
    case "server":
      return !chose("start", "nocturne") && chose("hosting", "self-host");
    default:
      return true;
  }
}

const isFinished = (chapter: Chapter, done: string[]) =>
  chapter.steps.every((step) => done.includes(step.id));

/** The answers and the finished steps. They stay in the browser's storage. */
class SetupGuide implements PlanInput {
  answers = $state<SavedGuide["answers"]>({});
  /** The questions a person left open with "Skip" or "I'm not sure". */
  open = $state<QuestionId[]>([]);
  name = $state("");
  /** Finished steps, by id. */
  done = $state<string[]>([]);
  /** Parts that the person left for later, by id. The guide does not offer them as the next part. */
  aside = $state<string[]>([]);
  /** The person reached the map, so a changed answer goes back to it. */
  mapped = $state(false);
  started = $state(false);
  /** The chapter that finished a moment ago. Its screen shows that one time, and not after Back. */
  fresh: string | undefined;
  /** Where the logo of a new answer starts its way into the picture on a phone. */
  travelsFrom: DOMRect | undefined;
  /** The plan is new, so the map puts it together one time. */
  assembling = false;

  readonly self = $derived(!this.has("who", "caregiver") && !this.has("who", "helper"));
  readonly questions = $derived(QUESTION_IDS.filter((id) => applies(id, this.answers)));
  readonly topics = $derived(
    this.has("start", "nocturne") ? TOPICS.filter((topic) => topic !== "hosting") : TOPICS
  );
  readonly plan = $derived(buildPlan(this));
  readonly picture = $derived(buildPicture(this));
  readonly begun = $derived(Object.keys(this.answers).length > 0 || this.open.length > 0);
  /** The chapter to do next; an optional one, or one for later, is never "next". */
  readonly next = $derived(
    this.plan.chapters.find(
      (chapter) => !chapter.optional && !this.aside.includes(chapter.id) && !this.finished(chapter)
    )
  );
  /** Each part that is not optional is finished, so nothing waits. */
  readonly complete = $derived(
    this.plan.chapters.every((chapter) => chapter.optional || this.finished(chapter))
  );
  /** Glucose shows in Nocturne. */
  readonly glucoseShows = $derived(
    this.plan.chapters.some((chapter) => chapter.glucose === true && this.finished(chapter))
  );

  has(question: QuestionId, option: string): boolean {
    return applies(question, this.answers) && (this.answers[question] ?? []).includes(option);
  }

  answered(question: QuestionId): boolean {
    return (this.answers[question] ?? []).length > 0;
  }

  answer(question: QuestionId, options: string[]): void {
    this.answers[question] = options;
    this.open = this.open.filter((id) => id !== question);
    const [choice] = options;
    // The other docs pages then show the same path.
    if (question === "hosting" && (choice === "managed" || choice === "self-host")) {
      hosting.choose(choice);
    }
    this.save();
  }

  leaveOpen(question: QuestionId): void {
    delete this.answers[question];
    if (!this.open.includes(question)) this.open.push(question);
    this.save();
  }

  /** The question after this one, or null for the map. A person who changes one answer goes back. */
  after(question: QuestionId): QuestionId | null {
    const rest = this.questions.slice(this.questions.indexOf(question) + 1);
    if (!this.mapped) return rest[0] ?? null;
    return rest.find((id) => !this.answered(id) && !this.open.includes(id)) ?? null;
  }

  before(question: QuestionId): QuestionId | null {
    return this.questions[this.questions.indexOf(question) - 1] ?? null;
  }

  /** Where a person who left during the questions continues. */
  firstUnanswered(): QuestionId | null {
    return this.questions.find((id) => !this.answered(id) && !this.open.includes(id)) ?? null;
  }

  finished(chapter: Chapter): boolean {
    return isFinished(chapter, this.done);
  }

  /** The finished parts that a new answer takes out of the plan or opens again. */
  undoneBy(question: QuestionId, options: string[]): Chapter[] {
    const answers = { ...this.answers, [question]: options };
    const has = (id: QuestionId, option: string) =>
      applies(id, answers) && (answers[id] ?? []).includes(option);
    const next = buildPlan({
      answers,
      done: this.done,
      self: !has("who", "caregiver") && !has("who", "helper"),
      name: this.name,
      has,
      answered: (id) => (answers[id] ?? []).length > 0,
    });
    const kept = next.chapters.filter((chapter) => isFinished(chapter, this.done));
    return this.plan.chapters.filter(
      (chapter) => this.finished(chapter) && !kept.some(({ id }) => id === chapter.id)
    );
  }

  setAside(chapter: Chapter): void {
    if (!this.aside.includes(chapter.id)) this.aside.push(chapter.id);
    this.save();
  }

  takeUp(chapter: Chapter): void {
    this.aside = this.aside.filter((id) => id !== chapter.id);
    this.save();
  }

  nextStep(chapter: Chapter): Step {
    return chapter.steps.find((step) => !this.done.includes(step.id)) ?? chapter.steps[0];
  }

  find(stepId: string): StepPlace | undefined {
    for (const chapter of this.plan.chapters) {
      const index = chapter.steps.findIndex((step) => step.id === stepId);
      if (index !== -1) return { chapter, step: chapter.steps[index], index };
    }
    return undefined;
  }

  finish(step: Step): void {
    if (!this.done.includes(step.id)) this.done.push(step.id);
    this.save();
  }

  reachMap(): void {
    if (this.mapped) return;
    this.mapped = true;
    this.assembling = true;
    this.save();
  }

  /** Browser only. */
  start(): void {
    if (this.started) return;
    docsSite.start();
    try {
      const raw = localStorage.getItem(STORAGE_KEY);
      const saved = raw === null ? undefined : Saved.safeParse(JSON.parse(raw)).data;
      if (saved && Date.now() - saved.savedAt < KEEP_MS) this.load(saved);
    } catch {
      // Storage is blocked or holds something else. The guide then starts empty.
    }
    this.started = true;
  }

  load(saved: SavedGuide): void {
    this.answers = { ...saved.answers };
    this.open = [...saved.open];
    this.name = saved.name;
    this.done = [...saved.done];
    this.aside = [...saved.aside];
    this.mapped = saved.mapped;
  }

  save(): void {
    const saved: z.infer<typeof Saved> = {
      answers: this.answers,
      open: this.open,
      name: this.name,
      done: this.done,
      aside: this.aside,
      mapped: this.mapped,
      savedAt: Date.now(),
    };
    try {
      localStorage.setItem(STORAGE_KEY, JSON.stringify(saved));
    } catch {
      // Storage is blocked. The plan holds for this page load.
    }
  }

  /** Forgets the plan, the name and the site address. */
  clear(): void {
    this.load(EMPTY);
    docsSite.clear();
    try {
      localStorage.removeItem(STORAGE_KEY);
    } catch {
      // See save.
    }
  }
}

const TOPICS: TopicId[] = ["who", "start", "glucose", "insulin", "places", "people", "hosting"];

export type { SetupGuide };
export const guide = new SetupGuide();
