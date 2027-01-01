import { DocsChoice } from "../choice/choice.svelte.js";
import { computerOf, COMPUTERS, type Computer } from "./computer-of.js";

/** The computer on which the reader enters the commands of a page. */
// @wc-ignore
export const computer = new DocsChoice<Computer>("nocturne-docs:computer", COMPUTERS, () =>
  computerOf(navigator)
);

export function computerName(system: Computer): string {
  switch (system) {
    case "windows":
      return "Windows";
    case "macos":
      return "Mac";
    case "linux":
      return "Linux";
  }
}

export function computerNames(systems: readonly Computer[]): string {
  return systems.map(computerName).join(" and ");
}
