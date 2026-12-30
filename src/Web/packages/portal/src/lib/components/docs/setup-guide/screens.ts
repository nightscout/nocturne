import { isCopy } from "./plan-copy.js";
import { QUESTION_IDS, type QuestionId } from "./types.js";

export type Screen =
  | { kind: "front" }
  | { kind: "map" }
  | { kind: "print" }
  | { kind: "device" }
  | { kind: "copy" }
  | { kind: "complete" }
  | { kind: "question"; id: QuestionId }
  | { kind: "step"; id: string; stuck: boolean }
  | { kind: "done"; id: string };

/**
 * The screen is in the hash, so Back works. The hash names a screen by an id of the plan. A name,
 * an address of a site and anything else that a person types never gets into it.
 */
export function screenOf(hash: string): Screen {
  if (isCopy(hash)) return { kind: "copy" };
  const [name, ...rest] = hash.replace(/^#/, "").split("/");
  const id = rest.join("/");
  if (id !== "") {
    if (name === "step" || name === "stuck") return { kind: "step", id, stuck: name === "stuck" };
    return name === "done" ? { kind: "done", id } : { kind: "front" };
  }
  const question = QUESTION_IDS.find((other) => other === name);
  if (question) return { kind: "question", id: question };
  return name === "map" || name === "print" || name === "device" || name === "complete"
    ? { kind: name }
    : { kind: "front" };
}

export function hashOf(screen: Screen): string {
  switch (screen.kind) {
    case "front":
    case "copy":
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
