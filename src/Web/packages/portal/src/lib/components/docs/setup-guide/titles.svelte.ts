import { sitePage } from "#lib/seo/pages.js";
import { endingOf } from "./ending.svelte.js";
import type { SetupGuide } from "./guide.svelte.js";
import { question } from "./questions.svelte.js";
import type { Screen } from "./screens.js";
import { chapterResult, stepText } from "./steps.svelte.js";

/**
 * The title of the page for one screen, so that the history and a screen reader tell the screens
 * apart. The history of a browser can be shared, so a title never has the name of a person.
 */
export function titleOf(screen: Screen, guide: SetupGuide): string {
  const own = sitePage("/docs/setup-guide", [])?.title ?? "";
  switch (screen.kind) {
    case "front":
      return own;
    case "map":
      return `The plan · ${own}`;
    case "question":
      return `${question(screen.id, { ...guide.reading.asker, name: "" }).title} · ${own}`;
    case "step": {
      const place = guide.find(screen.id);
      if (!place) return own;
      const { title } = stepText(place.step, place.chapter.id, guide.stepReader);
      return screen.stuck ? `Help: ${title} · ${own}` : `${title} · ${own}`;
    }
    case "done": {
      const chapter = guide.plan.chapters.find(({ id }) => id === screen.id);
      return chapter ? `${chapterResult(chapter, guide.stepReader)} · ${own}` : own;
    }
    case "complete":
      return `${endingOf(guide).title} · ${own}`;
    case "device":
      return `Continue on another device · ${own}`;
    case "copy":
      return `A plan from a link · ${own}`;
    case "print":
      return `One page to print · ${own}`;
  }
}
