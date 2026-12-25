import { toast } from "svelte-sonner";
import { permissionGatedMutationError } from "#lib/forms/index.js";
import { restoreStateSpan } from "#lib/api/generated/stateSpans.generated.remote.js";

/** What a refused write of a marked period says. Each one needs glucose write. */
export function exclusionWriteError(err: unknown): string {
  return permissionGatedMutationError(
    err,
    "To mark a period, you must have the glucose.readwrite permission."
  );
}

const MINUTE_MS = 60_000;

/**
 * True for an end that the API refuses from a caller who can see the last 24 hours only. The API
 * keeps the same minute of margin.
 */
export function isBeforeLastDay(endMills: number): boolean {
  return endMills < Date.now() - 24 * 60 * MINUTE_MS + MINUTE_MS;
}

/**
 * Shows that a period is removed, with an Undo that restores the removed span. A new mark over the
 * same time could not replace one with no end, which the API refuses.
 */
export function offerUndo(message: string, id: string, onRestored: () => void) {
  toast(message, {
    duration: 10_000,
    action: {
      label: "Undo",
      onClick: async () => {
        try {
          await restoreStateSpan(id);
          onRestored();
        } catch (err) {
          toast.error(exclusionWriteError(err));
        }
      },
    },
  });
}
