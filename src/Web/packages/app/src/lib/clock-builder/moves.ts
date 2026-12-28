/** Moves of an element on the canvas from the keyboard, where a pointer drags it instead. */

import { createInternalRow } from "./factories";
import type { ClockElement } from "#lib/api/index.js";
import type { InternalRow } from "./types";

export type MoveDirection = "left" | "right" | "up" | "down";

/** A background chart fills the canvas, so it has no place among the elements of its row. */
export function isBackgroundChart(element: ClockElement): boolean {
  return element.type === "chart" && (element.chartConfig?.asBackground ?? false);
}

const drawn = (row: InternalRow) => row.elements.filter((element) => !isBackgroundChart(element));

/** The row of an element and its place among the drawn elements there, both from 0. */
export function elementPlace(
  rows: readonly InternalRow[],
  id: string
): { row: number; position: number } | null {
  for (const [row, { elements }] of rows.entries()) {
    const position = drawn({ _id: "", elements }).findIndex((element) => element._id === id);
    if (position >= 0) return { row, position };
  }
  return null;
}

/**
 * The rows after a step in `direction`, or null when the element cannot go further. A step up from
 * the first row or down from the last makes a new row, as a drop beyond them does, unless the
 * element is alone in its row; a row it leaves empty goes.
 */
export function moveElement(
  rows: readonly InternalRow[],
  id: string,
  direction: MoveDirection
): InternalRow[] | null {
  const place = elementPlace(rows, id);
  if (!place) return null;
  const source = rows[place.row];
  const siblings = drawn(source);
  const element = siblings[place.position];

  if (direction === "left" || direction === "right") {
    const other = siblings[place.position + (direction === "left" ? -1 : 1)];
    if (!other) return null;
    const elements = source.elements.map((e) =>
      e === element ? other : e === other ? element : e
    );
    return rows.map((row) => (row === source ? { ...row, elements } : row));
  }

  const target = rows[place.row + (direction === "up" ? -1 : 1)];
  if (!target && siblings.length === 1) return null;

  const moved = rows.flatMap((row) => {
    if (row === source) {
      const elements = row.elements.filter((e) => e !== element);
      return elements.length > 0 ? [{ ...row, elements }] : [];
    }
    if (row === target) {
      const elements = [...row.elements];
      const before = drawn(row)[place.position];
      elements.splice(before ? elements.indexOf(before) : elements.length, 0, element);
      return [{ ...row, elements }];
    }
    return [row];
  });
  if (target) return moved;
  const added = createInternalRow([element]);
  return direction === "up" ? [added, ...moved] : [...moved, added];
}
