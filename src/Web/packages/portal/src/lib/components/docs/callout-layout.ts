import type { Size } from './screenshot-view.js';

/** A rectangle in CSS pixels, measured from the top left of the screenshot as it is shown. */
export interface Box {
    x: number;
    y: number;
    width: number;
    height: number;
}

/** Space between a chip and the element it names, and between two chips. */
const GAP = 6;
/** Space kept clear between a chip and the edge of the screenshot. */
const INSET = 4;
/**
 * The widest a chip may be, as a share of the screenshot's width. Wider, as on a phone, the chips
 * hide most of the screenshot they explain and land far from their anchors.
 */
const MAX_CHIP_SHARE = 0.4;

function overlaps(a: Box, b: Box, margin = 0): boolean {
    return (
        a.x < b.x + b.width + margin &&
        b.x < a.x + a.width + margin &&
        a.y < b.y + b.height + margin &&
        b.y < a.y + a.height + margin
    );
}

function clamp(value: number, min: number, max: number): number {
    return Math.min(max, Math.max(min, value));
}

/** How many rows further out than the first a chip may stack below or above its anchor. */
const EXTRA_ROWS = 2;

/**
 * The places a chip can go beside its anchor, in order of preference: below, then a row further
 * below for anchors side by side whose chips cannot share a row, above, right, left, then rows
 * further out. Below comes first because a toolbar's anchors usually have a page header above
 * them. A chip below or above lines up with the anchor's centre, start or end, so it can step off
 * the text beside it. Each is slid along its side to stay inside the frame, so it can end up over
 * the anchor; the search rejects that. `rows` counts the chip rows between a place and its anchor,
 * and `between` is the strip they span.
 */
function candidates(frame: Size, anchor: Box, chip: Size): { box: Box; rank: number; rows: number; between: Box | null }[] {
    const x = (value: number) => clamp(value, INSET, frame.width - INSET - chip.width);
    const y = (value: number) => clamp(value, INSET, frame.height - INSET - chip.height);
    const alignments = [
        anchor.x + anchor.width / 2 - chip.width / 2,
        anchor.x,
        anchor.x + anchor.width - chip.width,
    ].map(x);
    const row = (top: number) => alignments.map((left) => ({ x: left, y: top }));
    const below = (rows: number) => ({ rows, points: row(anchor.y + anchor.height + GAP + rows * (chip.height + GAP)) });
    const above = (rows: number) => ({ rows, points: row(anchor.y - (rows + 1) * (chip.height + GAP)) });
    const centreY = y(anchor.y + anchor.height / 2 - chip.height / 2);
    const further = Array.from({ length: EXTRA_ROWS - 1 }, (_, i) => [below(i + 2), above(i + 1)]).flat();
    return [
        below(0),
        below(1),
        above(0),
        { rows: 0, points: [{ x: anchor.x + anchor.width + GAP, y: centreY }] },
        { rows: 0, points: [{ x: anchor.x - GAP - chip.width, y: centreY }] },
        ...further,
    ].flatMap(({ rows, points }, rank) =>
        points.map((point) => {
            const box = { ...point, width: chip.width, height: chip.height };
            const top = Math.min(box.y + box.height, anchor.y + anchor.height);
            const bottom = Math.max(box.y, anchor.y);
            const between = rows === 0 ? null : { x: box.x, y: top, width: box.width, height: bottom - top };
            return { box, rank, rows, between };
        }),
    );
}

function inside(frame: Size, box: Box): boolean {
    return (
        box.x >= INSET - 0.5 &&
        box.y >= INSET - 0.5 &&
        box.x + box.width <= frame.width - INSET + 0.5 &&
        box.y + box.height <= frame.height - INSET + 0.5
    );
}

/**
 * What one step down a chip's order of sides costs, against the detail it hides, where 1 is a part
 * of the screenshot as busy as the whole is on average. Small, so the order decides only between
 * places about as clear.
 */
const SIDE_COST = 0.1;

/**
 * What each row between a chip and its anchor costs, on the same scale. A chip a row away sits
 * against some other element and can read as its label, so it moves away only to leave text or a
 * control clear.
 */
const ROW_COST = 1;

/**
 * The most a chip may hide, on the same scale. Past it a chip covers text or a control the reader
 * needs, and numbered markers with a legend take the chips' place.
 */
const MAX_HIDDEN = 1.5;

/**
 * The most a chip a row or more from its anchor may have between them, as mean detail. More, and
 * the chip reads as the label of what lies between.
 */
const MAX_BETWEEN = 1;

/**
 * The detail under the busiest square of a box, a square as tall as the box. A chip over one word
 * hides that word, however clear the rest of the chip's length is.
 */
function busiest(box: Box, hidden: (box: Box) => number): number {
    const side = Math.min(box.height, box.width);
    const step = side / 2;
    let most = hidden({ x: box.x + box.width - side, y: box.y, width: side, height: side });
    for (let x = box.x; x + side <= box.x + box.width; x += step) {
        most = Math.max(most, hidden({ x, y: box.y, width: side, height: side }));
    }
    return most;
}

/**
 * Places one chip beside each anchor so that every chip is inside the frame, covers no anchor,
 * touches no other chip, hides no more than `limit`, by `hidden`, the mean detail under a box, and
 * has nothing between it and its anchor. Of every combination of places that does, it takes the
 * one whose chips hide the least and sit nearest their anchors; the order of sides decides between
 * equals. Null when no combination works, or when a chip is too wide for the frame, as on a narrow
 * screen.
 */
export function placeBeside(
    frame: Size,
    anchors: Box[],
    chips: Size[],
    hidden: (box: Box) => number = () => 0,
    limit = MAX_HIDDEN,
): Box[] | null {
    if (chips.some((chip) => chip.width > frame.width * MAX_CHIP_SHARE)) return null;

    const options = anchors.map((anchor, i) =>
        candidates(frame, anchor, chips[i])
            .filter(({ box }) => inside(frame, box) && !anchors.some((other) => overlaps(box, other)))
            .filter(({ between }) => between === null || hidden(between) <= MAX_BETWEEN)
            .map(({ box, rank, rows }) => ({ box, rank, rows, hides: busiest(box, hidden) }))
            .filter(({ hides }) => hides <= limit)
            .map(({ box, rank, rows, hides }) => ({ box, cost: hides + rank * SIDE_COST + rows * ROW_COST })),
    );

    let best: Box[] | null = null;
    let bestCost = Infinity;
    const placed: Box[] = [];

    const place = (index: number, cost: number) => {
        if (cost >= bestCost) return;
        if (index === anchors.length) {
            best = [...placed];
            bestCost = cost;
            return;
        }
        for (const option of options[index]) {
            if (placed.some((other) => overlaps(option.box, other, GAP))) continue;
            placed.push(option.box);
            place(index + 1, cost + option.cost);
            placed.pop();
        }
    };

    place(0, 0);
    return best;
}

/**
 * Places a numbered marker beside each anchor, for when the labelled chips do not fit. A marker
 * may hide any amount, being small. Where even a marker finds no place, it sits on the anchor's
 * top left corner, kept inside the frame.
 */
export function placeMarkers(
    frame: Size,
    anchors: Box[],
    marker: Size,
    hidden: (box: Box) => number = () => 0,
): Box[] {
    return (
        placeBeside(
            frame,
            anchors,
            anchors.map(() => marker),
            hidden,
            Infinity,
        ) ??
        anchors.map((anchor) => ({
            x: clamp(anchor.x - marker.width / 2, INSET, frame.width - INSET - marker.width),
            y: clamp(anchor.y - marker.height / 2, INSET, frame.height - INSET - marker.height),
            ...marker,
        }))
    );
}
