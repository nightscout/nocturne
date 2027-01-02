import { misfits, planOf, readAnswers, selectedOptions, setupEnds } from "./answers.js";
import { earlierIds } from "./earlier-steps.js";
import { idsOfAccounts } from "./still-on.js";
import { planFor } from "./plan.js";
import { APP_NOT_SURE, NO_PHONE } from "./questions.svelte.js";
import { QUESTION_IDS, type Answers, type QuestionId } from "./types.js";

/** What a link brings to another device. It has no place for a name, an address or a sign-in. */
export interface PlanCopy {
  readonly answers: Answers;
  readonly open: readonly QuestionId[];
  readonly done: readonly string[];
  readonly aside: readonly string[];
  /** The person saw the plan, and not only the questions. */
  readonly mapped: boolean;
}

const COPY = "copy";
const END = "end";
const SEPARATOR = ".";
/** 2 to the power of 30 has this many digits to the base of 36. */
const MARK_LENGTH = 6;

/**
 * A short mark for a step (30 bits of FNV-1a and a final mix). The ids of all finished steps are
 * too long for a code that a phone can read, and a position in the plan names another step after
 * the plan of the guide changes.
 */
export function stepMark(id: string): string {
  let hash = 0x811c9dc5;
  for (let index = 0; index < id.length; index++) {
    hash = Math.imul(hash ^ id.charCodeAt(index), 0x01000193);
  }
  hash = Math.imul(hash ^ (hash >>> 16), 0x85ebca6b);
  return ((hash ^ (hash >>> 13)) >>> 2).toString(36).padStart(MARK_LENGTH, "0");
}

/** A mark for all that is in a link, so that a link with a missing end does not pass for a plan. */
export function endOf(parameters: URLSearchParams): string {
  const entries = [...parameters].filter(([name]) => name !== END);
  return stepMark(JSON.stringify(entries));
}

/** Only what the guide offers, so no text that somebody put into the storage or a link gets out. */
function known(answers: Answers, open: readonly string[]): Pick<PlanCopy, "answers" | "open"> {
  const reading = readAnswers(answers);
  const otherPhone = misfits(reading, answers);
  const chosen = reading.questions.map((id) => {
    const ids = selectedOptions(reading, answers, id).map((option) => option.id);
    ids.push(...otherPhone.filter((m) => m.question === id).map(({ option }) => option.id));
    // The order of the person says which chat app is the first one.
    if (id === "app" && reading.asker.phone === NO_PHONE) ids.push(APP_NOT_SURE);
    return [id, [...new Set(answers[id])].filter((answer) => ids.includes(answer))] as const;
  });
  return {
    answers: Object.fromEntries(chosen.filter(([, ids]) => ids.length > 0)),
    open: chosen.filter(([id, ids]) => ids.length === 0 && open.includes(id)).map(([id]) => id),
  };
}

/** Each step that can count for these answers, also after the first-run setup of the site. */
function stepsFor(answers: Answers): string[] {
  const { selections } = readAnswers(answers);
  // The steps of an app that does not fit the phone stay finished, for when the phone changes back.
  const everyPhone = readAnswers({ ...answers, phone: [], viewer: [] }).selections;
  // The link does not say what domain the person has, and one of their own adds steps.
  const plans = [{}, { ownDomain: true }, { hasSite: true }].flatMap((more) =>
    [selections, everyPhone].map((each) => planFor({ ...each, ...more }))
  );
  return [
    ...plans.flatMap(({ chapters }) => chapters.flatMap(({ steps }) => steps.map(({ id }) => id))),
    // An account that is on stays on, also when the plan has no place for it any more.
    ...idsOfAccounts(),
    ...setupEnds("hosted"),
    ...setupEnds("self-hosted"),
  ];
}

/** The fragment of the link. A browser does not send a fragment to a server. */
export function copyFragment({ answers, open, done, aside, mapped }: PlanCopy): string {
  const own = known(answers, open);
  const steps = stepsFor(own.answers).filter((id) => done.includes(id));
  const chapters = planOf(readAnswers(own.answers), steps).chapters.map(({ id }) => id);
  const parameters = new URLSearchParams({ [COPY]: mapped ? "plan" : "questions" });
  const add = (name: string, values: readonly string[]) => {
    if (values.length > 0) parameters.set(name, [...new Set(values)].join(SEPARATOR));
  };
  for (const id of QUESTION_IDS) add(id, own.answers[id] ?? []);
  add("open", own.open);
  add("done", steps.map(stepMark));
  add(
    "later",
    chapters.filter((id) => aside.includes(id))
  );
  parameters.set(END, endOf(parameters));
  return `#${parameters}`;
}

/** Also for a link that ends inside its first word. */
export const isCopy = (hash: string) =>
  hash.startsWith(`#${COPY}=`) || (hash !== "" && `#${COPY}=`.startsWith(hash));

/**
 * The plan in a link, or null when the link is not complete: a shorter plan can hide steps. Anybody
 * can write the link, so only known ids come out.
 */
export function readCopy(hash: string): PlanCopy | null {
  if (!isCopy(hash)) return null;
  const parameters = new URLSearchParams(hash.slice(1));
  if (parameters.get(END) !== endOf(parameters)) return null;
  const list = (name: string) => parameters.get(name)?.split(SEPARATOR) ?? [];
  const { answers, open } = known(
    Object.fromEntries(QUESTION_IDS.map((id) => [id, list(id)])),
    list("open")
  );
  if (Object.keys(answers).length + open.length === 0) return null;
  const marks = list("done");
  const done = [...new Set(stepsFor(answers))].filter((id) =>
    [id, ...earlierIds(id)].some((known) => marks.includes(stepMark(known)))
  );
  const later = list("later");
  return {
    answers,
    open,
    done,
    aside: planOf(readAnswers(answers), done)
      .chapters.map(({ id }) => id)
      .filter((id) => later.includes(id)),
    mapped: parameters.get(COPY) === "plan",
  };
}
