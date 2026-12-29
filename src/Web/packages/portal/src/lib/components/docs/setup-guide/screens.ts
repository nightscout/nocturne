import { goto } from "$app/navigation";
import { resolve } from "$app/paths";
import { QUESTION_IDS, type QuestionId } from "./types.js";

export type Screen =
  | { kind: "front" }
  | { kind: "map" }
  | { kind: "print" }
  | { kind: "complete" }
  | { kind: "question"; id: QuestionId }
  | { kind: "step"; id: string; stuck: boolean }
  | { kind: "done"; id: string };

/** The screen is in the hash, so Back works and the address has no answers in it. */
export function screenOf(hash: string): Screen {
  const [name, id] = hash.replace(/^#/, "").split("/");
  const question = QUESTION_IDS.find((candidate) => candidate === name);
  if (question) return { kind: "question", id: question };
  if (name === "map" || name === "print" || name === "complete") return { kind: name };
  if ((name === "step" || name === "stuck") && id) {
    return { kind: "step", id, stuck: name === "stuck" };
  }
  if (name === "done" && id) return { kind: "done", id };
  return { kind: "front" };
}

export function hashOf(screen: Screen): string {
  switch (screen.kind) {
    case "front":
      return "";
    case "question":
      return `#${screen.id}`;
    case "step":
      return `#${screen.stuck ? "stuck" : "step"}/${screen.id}`;
    case "done":
      return `#done/${screen.id}`;
    default:
      return `#${screen.kind}`;
  }
}

export function open(screen: Screen): void {
  // The screen moves the focus to its own heading.
  // eslint-disable-next-line svelte/no-navigation-without-resolve -- the resolved page plus a hash
  void goto(`${resolve("/docs/setup-guide")}${hashOf(screen)}`, { reset: false });
}
