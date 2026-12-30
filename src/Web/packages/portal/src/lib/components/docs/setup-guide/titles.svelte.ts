import { sitePage } from "#lib/seo/pages.js";
import type { SetupGuide } from "./guide.svelte.js";
import { question } from "./questions.svelte.js";
import type { Screen } from "./screens.js";

/**
 * The title of the page for one screen, so that the history and a screen reader tell the screens
 * apart. The history of a browser can be shared, so a title never has the name of a person.
 */
export function titleOf(screen: Screen, { reading }: SetupGuide): string {
  const own = sitePage("/docs/setup-guide", [])?.title ?? "";
  switch (screen.kind) {
    case "front":
      return own;
    case "map":
      return `The plan · ${own}`;
    case "question":
      return `${question(screen.id, { ...reading.asker, name: "" }).title} · ${own}`;
  }
}
