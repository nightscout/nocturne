/** The horizontal extent of the field, on the x axis of the chart card. */
export interface FieldEdges {
  left: number;
  right: number;
}

export interface ReadingLinePath {
  /** The stroke below the drip, whose last point is the reading. */
  line: string;
  /** The stroke from the edge of the field, for a line without a drip. */
  whole: string;
  /** Where the stroke crosses the chart, for the edge that sets it off from the lanes. */
  edge: string;
  /** The rounded piece that carries the colour of the field into the stroke. */
  drip: string;
  /** The y at which the drip has narrowed to the stroke. */
  dripEnd: number;
}

export const LINE_WIDTH = 2.5;
const HALF = LINE_WIDTH / 2;

const px = (value: number) => Math.round(value * 100) / 100;

/**
 * The line from the lower edge of the field, which is at y 0, to the reading at `x`, `y`: straight
 * down from a reading's place under the field, else along the seam to the reading's x and down.
 */
export function readingLinePath(
  { x, y }: { x: number; y: number },
  { left, right }: FieldEdges
): ReadingLinePath | null {
  if (y <= LINE_WIDTH) return null;

  if (x >= left && x <= right) {
    const toLeft = Math.max(HALF, Math.min(30, x - left));
    const toRight = Math.max(HALF, Math.min(30, right - x));
    const end = Math.min(34, y * 0.75);
    const down = `M${px(x)} ${px(end)}V${px(y)}`;
    return {
      line: down,
      whole: `M${px(x)} 0V${px(y)}`,
      edge: down,
      drip:
        `M${px(x - toLeft)} -1H${px(x + toRight)}V0` +
        `C${px(x + HALF + (toRight - HALF) * 0.41)} 0 ${px(x + HALF)} ${px(end * 0.26)} ${px(x + HALF)} ${px(end)}` +
        `H${px(x - HALF)}` +
        `C${px(x - HALF)} ${px(end * 0.26)} ${px(x - HALF - (toLeft - HALF) * 0.41)} 0 ${px(x - toLeft)} 0Z`,
      dripEnd: end,
    };
  }

  // The reading is beside the field: `side` points from the field to it.
  const side = x < left ? -1 : 1;
  const from = side < 0 ? left : right;
  const gap = Math.abs(from - x);
  const radius = Math.min(14, gap, y * 0.6);
  const foot = Math.min(34, gap);
  const rise = Math.min(12, y * 0.4);
  const down = `${px(HALF + radius)}V${px(y)}`;
  const line =
    `M${px(from)} ${HALF}H${px(x - side * radius)}` + `Q${px(x)} ${HALF} ${px(x)} ${down}`;
  return {
    line,
    whole: line,
    edge: `M${px(x)} ${down}`,
    drip:
      `M${px(from)} ${px(-rise)}` +
      `C${px(from)} ${px(-rise * 0.26)} ${px(from + side * foot * 0.26)} 0 ${px(from + side * foot)} 0` +
      `V${LINE_WIDTH}H${px(from - side)}V${px(-rise)}Z`,
    dripEnd: LINE_WIDTH,
  };
}
