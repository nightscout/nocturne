import type { SetupGuide } from "./guide.svelte.js";
import { product } from "./products.js";
import { isExtra } from "./progress.js";
import { alarmSources } from "./steps.svelte.js";
import { chapterTitle, waitText } from "./text.svelte.js";

export interface Ending {
  readonly title: string;
  readonly lines: readonly string[];
}

/**
 * What is true when nothing is left to do. A setup is complete only when glucose shows and no part
 * waits: with a part that waits, the data of the person can still depend on Nightscout.
 */
export function endingOf(guide: SetupGuide): Ending {
  const { plan, moves, reading } = guide;
  const waits = guide.waiting.filter((chapter) => !isExtra(chapter, guide.done));
  const handOver = reading.selections.handOver === true;
  const whole = guide.glucoseShows && waits.length === 0 && !handOver;
  const nightscout = plan.chapters.find((chapter) => isExtra(chapter, guide.done));

  const lines: string[] = [];
  if (whole) lines.push("Nothing else is necessary. This page can stay closed now.");
  if (handOver) {
    lines.push(
      "The site gets its new owner when the person accepts your link. The new owner then sets up the alerts. Do not count on an alert from Nocturne before that."
    );
  }
  if (guide.unreadable) lines.push(guide.unreadable);
  for (const chapter of waits) {
    // The line above says it for the glucose.
    if (guide.unreadable && (chapter.id === "first-reading" || chapter.id === "glucose")) continue;
    if (chapter.status === "not-yet" && chapter.notYet.length === 0) {
      lines.push(`${chapterTitle(chapter.id, moves)}: ${waitText(chapter, guide.hasNightscout)}`);
    }
    for (const id of chapter.notYet) {
      lines.push(`${product(id).name}: Nocturne has no way for it yet.`);
    }
  }
  const canStay = guide.hasNightscout ? nightscout : undefined;
  if (canStay && canStay.status !== "to-do") {
    lines.push("Leave Nightscout on. Some of the data or the people still need it.");
  } else if (canStay && !guide.finished(canStay)) {
    lines.push("Nightscout can stay on. Turning it off is optional.");
  }
  lines.push(
    `Keep the alarms of ${alarmSources(guide.stepReader)} on. Nocturne does not replace them.`
  );
  return {
    title: handOver
      ? "Your part is done"
      : whole
        ? "Your setup is complete"
        : "You did all that is possible now",
    lines,
  };
}
