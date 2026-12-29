import { z } from "zod";
import { docsSite } from "#lib/components/docs/site/site.svelte.js";
import { hosting } from "#lib/components/docs/hosting/hosting.svelte.js";
import { isFinished, planOf, readAnswers, selectedOptions } from "./answers.js";
import { pictureOf } from "./picture.svelte.js";
import type { Chapter } from "./plan.js";
import { DISPLAYS, question } from "./questions.svelte.js";
import {
  QUESTION_IDS,
  type Answers,
  type Option,
  type Question,
  type QuestionId,
  type TopicId,
} from "./types.js";

// @wc-ignore
const STORAGE_KEY = "nocturne-docs:setup-guide";
const KEEP_MS = 90 * 24 * 60 * 60 * 1000;
export const NAME_LENGTH = 40;

const Saved = z.object({
  answers: z.record(z.string(), z.array(z.string())),
  open: z.array(z.string()),
  name: z.string().max(NAME_LENGTH),
  done: z.array(z.string()),
  mapped: z.boolean(),
  savedAt: z.number(),
});
type SavedGuide = z.infer<typeof Saved>;

function readSaved(raw: string | null): SavedGuide | undefined {
  try {
    const saved = raw === null ? undefined : Saved.safeParse(JSON.parse(raw)).data;
    return saved && Date.now() - saved.savedAt < KEEP_MS ? saved : undefined;
  } catch {
    return undefined;
  }
}

const EMPTY = { answers: {}, open: [], name: "", done: [], mapped: false };

const TOPICS: readonly TopicId[] = [
  "who",
  "start",
  "glucose",
  "insulin",
  "places",
  "people",
  "hosting",
];

/** The answers and the finished steps of one person. They stay in the storage of the browser. */
export class SetupGuide {
  answers = $state<Answers>({});
  /** The questions a person left open with "Skip" or "I'm not sure". */
  open = $state<QuestionId[]>([]);
  name = $state("");
  /** Finished steps, by the id that the plan gives them. */
  done = $state<string[]>([]);
  /** The person saw the plan, so a changed answer is held until they save it. */
  mapped = $state(false);
  /** The page runs in a browser and has read what it saved. */
  started = $state(false);
  /** Where the logo of a new answer starts its way into the picture on a phone. */
  travelsFrom: DOMRect | undefined;

  readonly reading = $derived(readAnswers(this.answers, this.name));
  readonly questions = $derived(this.reading.questions);
  readonly topics = $derived(
    TOPICS.filter((topic) => this.questions.some((id) => this.question(id).topic === topic))
  );
  readonly plan = $derived(planOf(this.reading, this.done));
  readonly picture = $derived(pictureOf(this.reading, this.answers));
  readonly begun = $derived(Object.keys(this.answers).length > 0 || this.open.length > 0);

  question(id: QuestionId): Question {
    return question(id, this.reading.asker);
  }

  /** The selected options of a question that applies. */
  selected(id: QuestionId): Option[] {
    return selectedOptions(this.reading, this.answers, id);
  }

  answered(id: QuestionId): boolean {
    return this.selected(id).length > 0;
  }

  answer(id: QuestionId, options: string[]): void {
    this.answers[id] = options;
    this.open = this.open.filter((other) => other !== id);
    // The other docs pages then show the same path.
    if (id === "hosting" && options.length > 0) {
      hosting.choose(options[0] === "self-hosted" ? "self-host" : "managed");
    }
    this.save();
  }

  leaveOpen(id: QuestionId): void {
    delete this.answers[id];
    if (!this.open.includes(id)) this.open.push(id);
    this.save();
  }

  call(name: string): void {
    this.name = name.slice(0, NAME_LENGTH);
    this.save();
  }

  /** Not answered, and not left open: the guide still has to ask it. */
  private waits(id: QuestionId): boolean {
    return !this.answered(id) && !this.open.includes(id);
  }

  /** A place that is new since the person said what they use in each place. */
  private get hasBarePlace(): boolean {
    const used = this.selected("displays").map((option) => option.id);
    return this.reading.asker.places.some(
      (place) => !DISPLAYS[place].some((display) => used.includes(display))
    );
  }

  /** The question after this one, or null for the plan. A person who changes one answer goes back. */
  after(id: QuestionId): QuestionId | null {
    if (this.mapped && id === "places" && this.hasBarePlace) return "displays";
    const rest = this.questions.slice(this.questions.indexOf(id) + 1);
    return (this.mapped ? rest.find((other) => this.waits(other)) : rest[0]) ?? null;
  }

  before(id: QuestionId): QuestionId | null {
    return this.questions[this.questions.indexOf(id) - 1] ?? null;
  }

  /** Where a person who left during the questions continues. */
  firstUnanswered(): QuestionId | null {
    return this.questions.find((id) => this.waits(id)) ?? null;
  }

  finished(chapter: Chapter): boolean {
    return isFinished(chapter, this.done);
  }

  /** The finished parts that a new answer takes out of the plan or opens again. */
  undoneBy(id: QuestionId, options: string[]): Chapter[] {
    const next = planOf(readAnswers({ ...this.answers, [id]: options }), this.done);
    const kept = next.chapters.filter((chapter) => this.finished(chapter)).map((c) => c.id);
    return this.plan.chapters.filter(
      (chapter) => this.finished(chapter) && !kept.includes(chapter.id)
    );
  }

  finish(stepId: string): void {
    if (!this.done.includes(stepId)) this.done.push(stepId);
    this.save();
  }

  reachMap(): void {
    if (this.mapped) return;
    this.mapped = true;
    this.save();
  }

  /** Browser only. */
  start(): void {
    if (this.started) return;
    docsSite.start();
    try {
      const saved = readSaved(localStorage.getItem(STORAGE_KEY));
      if (saved) this.load(saved);
    } catch {
      // Storage is blocked. The guide then starts empty.
    }
    this.started = true;
  }

  /**
   * Another tab saved or cleared the guide. Without this, the next click here brings the old one
   * back.
   */
  sync({ key, newValue }: Pick<StorageEvent, "key" | "newValue">): void {
    if (key !== null && key !== STORAGE_KEY) return;
    this.load(readSaved(newValue) ?? EMPTY);
  }

  /** An older guide can have saved a question that is not here now. */
  private load(saved: Omit<SavedGuide, "savedAt">): void {
    this.answers = Object.fromEntries(
      QUESTION_IDS.flatMap((id) => (saved.answers[id] ? [[id, [...saved.answers[id]]]] : []))
    );
    this.open = QUESTION_IDS.filter((id) => saved.open.includes(id));
    this.name = saved.name;
    this.done = [...saved.done];
    this.mapped = saved.mapped;
  }

  private save(): void {
    const { answers, open, name, done, mapped } = this;
    const saved: z.infer<typeof Saved> = { answers, open, name, done, mapped, savedAt: Date.now() };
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

export const guide = new SetupGuide();
