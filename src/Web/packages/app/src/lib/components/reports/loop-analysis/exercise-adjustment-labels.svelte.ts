import {
  AdjustmentKind,
  type AppliedExerciseAdjustments,
  type ExerciseAdjustmentRow,
} from "#lib/api/index.js";
import { bgLabel, bgRange, bgText, formatList } from "#lib/utils/formatting.js";
import { formatMinutesDuration } from "#lib/utils/duration.svelte.js";
import { plural } from "#lib/utils/plural.js";

/** Built per call so wuchale reads them in the current locale. */
export function adjustmentKindLabel(kind: AdjustmentKind | undefined): string {
  return kind === AdjustmentKind.Override ? "Override" : "Temporary target";
}

/**
 * The target range and insulin percentage a row ran with, or null when it has
 * neither.
 */
export function adjustmentValues(row: ExerciseAdjustmentRow): string | null {
  const parts: string[] = [];
  const low = row.targetLowMgdl ?? row.targetHighMgdl;
  const high = row.targetHighMgdl ?? row.targetLowMgdl;
  if (low != null && high != null)
    parts.push(
      low === high ? `${bgText(low)} ${bgLabel()}` : bgRange(low, high)
    );
  if (row.insulinPercent != null) parts.push(`${row.insulinPercent}% insulin`);
  return parts.length > 0 ? parts.join(", ") : null;
}

/** The name of a row, or its values when it has no name of its own. */
export function adjustmentName(row: ExerciseAdjustmentRow): string {
  return row.identity?.name ?? adjustmentValues(row) ?? "No name and no values";
}

/** How often a row ran and for how long, or that it never ran. */
export function adjustmentUse(row: ExerciseAdjustmentRow): string {
  const uses = row.uses ?? 0;
  if (uses === 0) return "Not used";
  const total = formatMinutesDuration((row.durationMs ?? 0) / 60_000);
  return `${plural(uses, ["Used # time", "Used # times"])}, ${total} in total`;
}

/** Why an override named like exercise is ticked, or that it is not counted. */
export function nameReason(counts: boolean): string {
  return counts
    ? "Counts as exercise because of its name."
    : "Its name is like an exercise name, but it does not count.";
}

/** The exercise spans, whatever app, device or entry wrote them. */
export function exerciseRecords(): string {
  return "exercise records from connected apps and devices";
}

/** What a Loop Analysis request counted as exercise, as one fact line. */
export function exerciseDefinition(
  applied: AppliedExerciseAdjustments | null | undefined
): string {
  const targets = applied?.markedTemporaryTargets ?? 0;
  const overrides = applied?.markedOverrides ?? 0;
  const parts = [
    exerciseRecords(),
    "overrides with an exercise word in the name",
  ];
  if (targets > 0)
    parts.push(
      plural(targets, [
        "# marked temporary target",
        "# marked temporary targets",
      ])
    );
  if (overrides > 0)
    parts.push(plural(overrides, ["# marked override", "# marked overrides"]));
  const cleared = applied?.clearedOverrides ?? 0;
  const line = `Exercise is the time of ${formatList(parts)}.`;
  if (cleared === 0) return line;
  return `${line} ${plural(cleared, [
    "# override with an exercise word in the name is cleared and does not count.",
    "# overrides with an exercise word in the name are cleared and do not count.",
  ])}`;
}
