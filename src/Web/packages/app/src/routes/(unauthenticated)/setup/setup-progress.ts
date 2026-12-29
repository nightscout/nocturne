import { z } from "zod";

const SETUP_PROGRESS_KEY = "nocturne.setup.progress";

const setupProgressSchema = z.object({
  /** Null until the person picks one. The steps before that are the same on each path. */
  path: z.enum(["fresh", "migration"]).nullable(),
  step: z.string(),
  furthest: z.string(),
  /** The connector chosen on the fresh path, or the connected Nightscout on the migration path. */
  connector: z.string().nullable(),
  /** What the finish step says the wizard achieved. */
  source: z.enum(["connector-saved", "uploader-receiving"]).nullable(),
  importResult: z.enum(["running", "background", "complete", "partial", "failed"]).nullable(),
});

/**
 * Where a pass through the signed-in half of setup has got to. It lives in session storage, so a
 * reload goes on from it and a new tab starts again. It holds step names, not positions, since the
 * steps of a path can change between builds.
 */
export type SetupProgress = z.infer<typeof setupProgressSchema>;

/**
 * The stored progress with its steps as positions in its own path's `steps`, or null when there is
 * none or it does not fit them.
 */
export function readSetupProgress(
  steps: Record<NonNullable<SetupProgress["path"]>, readonly { id: string }[]>
): (Omit<SetupProgress, "step" | "furthest"> & { step: number; furthest: number }) | null {
  let stored: unknown;
  try {
    stored = JSON.parse(globalThis.sessionStorage?.getItem(SETUP_PROGRESS_KEY) ?? "null");
  } catch {
    // Blocked site data or a value another version wrote: setup starts from its first step.
    return null;
  }
  const parsed = setupProgressSchema.safeParse(stored);
  if (!parsed.success) return null;

  const position = (id: string) =>
    steps[parsed.data.path ?? "fresh"].findIndex((step) => step.id === id);
  const step = position(parsed.data.step);
  if (step < 0) return null;
  return { ...parsed.data, step, furthest: Math.max(step, position(parsed.data.furthest)) };
}

export function writeSetupProgress(progress: SetupProgress): void {
  try {
    globalThis.sessionStorage?.setItem(SETUP_PROGRESS_KEY, JSON.stringify(progress));
  } catch {
    // Blocked site data costs only the return to the same step after a reload.
  }
}

export function clearSetupProgress(): void {
  try {
    globalThis.sessionStorage?.removeItem(SETUP_PROGRESS_KEY);
  } catch {
    // Nothing could be stored either.
  }
}
