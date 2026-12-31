import { guide } from "./guide.svelte.js";
import { open } from "./open.js";
import type { Chapter } from "./plan.js";

/** What follows the last thing to do in a part. */
export function endPart(chapter: Chapter): void {
  guide.light(chapter);
  open(
    guide.complete && chapter.id !== "first-reading"
      ? { kind: "complete" }
      : { kind: "done", id: chapter.id }
  );
}
