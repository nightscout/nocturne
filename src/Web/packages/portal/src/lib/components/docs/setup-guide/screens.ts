import { QUESTION_IDS, type QuestionId } from "./types.js";

export type Screen = { kind: "front" } | { kind: "map" } | { kind: "question"; id: QuestionId };

/** The screen is in the hash, so Back works. The hash names a screen and never has an answer in it. */
export function screenOf(hash: string): Screen {
  const name = hash.replace(/^#/, "");
  const question = QUESTION_IDS.find((id) => id === name);
  if (question) return { kind: "question", id: question };
  return name === "map" ? { kind: "map" } : { kind: "front" };
}

export function hashOf(screen: Screen): string {
  switch (screen.kind) {
    case "front":
      return "";
    case "map":
      return "#map";
    case "question":
      return `#${screen.id}`;
  }
}
