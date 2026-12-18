import { describe, expect, it } from 'vitest';
import { placeBeside, placeMarkers, type Box } from './callout-layout';

const frame = { width: 800, height: 500 };
const chip = { width: 160, height: 24 };

function overlaps(a: Box, b: Box): boolean {
    return a.x < b.x + b.width && b.x < a.x + a.width && a.y < b.y + b.height && b.y < a.y + a.height;
}

function within(box: Box, size: { width: number; height: number }): boolean {
    return box.x >= 0 && box.y >= 0 && box.x + box.width <= size.width && box.y + box.height <= size.height;
}

describe('placeBeside', () => {
    it('puts a chip under its anchor when there is room', () => {
        const anchor = { x: 300, y: 100, width: 200, height: 40 };
        const [box] = placeBeside(frame, [anchor], [chip])!;
        expect(box.y).toBeGreaterThanOrEqual(anchor.y + anchor.height);
        expect(box.x + box.width / 2).toBeCloseTo(anchor.x + anchor.width / 2);
    });

    it('keeps three chips for one toolbar apart and off every control', () => {
        // The food catalog's search box, favourites button and sort menu, side by side.
        const anchors = [
            { x: 20, y: 30, width: 560, height: 36 },
            { x: 590, y: 30, width: 90, height: 36 },
            { x: 690, y: 30, width: 90, height: 36 },
        ];
        const boxes = placeBeside(frame, anchors, [
            { width: 200, height: 24 },
            { width: 170, height: 24 },
            { width: 170, height: 24 },
        ])!;
        expect(boxes).not.toBeNull();
        for (const [i, box] of boxes.entries()) {
            expect(within(box, frame)).toBe(true);
            for (const anchor of anchors) expect(overlaps(box, anchor)).toBe(false);
            for (const other of boxes.slice(i + 1)) expect(overlaps(box, other)).toBe(false);
        }
    });

    it('slides a chip along its side to stay inside the frame', () => {
        const anchor = { x: 0, y: 100, width: 40, height: 40 };
        const [box] = placeBeside(frame, [anchor], [chip])!;
        expect(box.x).toBeGreaterThanOrEqual(0);
        expect(within(box, frame)).toBe(true);
    });

    it('gives a later chip room by moving an earlier one off its first choice', () => {
        // Below the first anchor is the only room for the second chip.
        const narrow = { width: 200, height: 120 };
        const anchors = [
            { x: 10, y: 10, width: 80, height: 30 },
            { x: 10, y: 80, width: 180, height: 30 },
        ];
        const boxes = placeBeside(narrow, anchors, [
            { width: 70, height: 20 },
            { width: 70, height: 20 },
        ]);
        expect(boxes).not.toBeNull();
        expect(overlaps(boxes![0], boxes![1])).toBe(false);
    });

    it('gives up when a label is too wide for the frame, as on a phone', () => {
        const phone = { width: 340, height: 400 };
        const anchor = { x: 20, y: 20, width: 100, height: 30 };
        expect(placeBeside(phone, [anchor], [{ width: 180, height: 24 }])).toBeNull();
    });

    it('keeps chips out of a busy header above their anchors', () => {
        const anchors = [
            { x: 600, y: 60, width: 80, height: 30 },
            { x: 690, y: 60, width: 80, height: 30 },
        ];
        // A page header above the toolbar.
        const headerAbove = (box: Box) => (box.y < 60 ? 2 : 0);
        const boxes = placeBeside(frame, anchors, [chip, chip], headerAbove)!;
        for (const box of boxes) expect(box.y).toBeGreaterThanOrEqual(60);
    });

    it('keeps a chip next to its anchor rather than a row away when both are clear', () => {
        const anchors = [
            { x: 600, y: 60, width: 80, height: 30 },
            { x: 690, y: 60, width: 80, height: 30 },
        ];
        const boxes = placeBeside(frame, anchors, [chip, chip])!;
        const rows = boxes.map((box) => (box.y < 60 ? 'above' : box.y < 100 + chip.height ? 'below' : 'further'));
        expect(rows.sort()).toEqual(['above', 'below']);
    });

    it('takes the side that hides the least of the screenshot', () => {
        const anchor = { x: 300, y: 200, width: 200, height: 40 };
        // Everything below the anchor is busy; above it is a plain margin.
        const busyBelow = (box: Box) => (box.y > anchor.y ? 1 : 0);
        const [box] = placeBeside(frame, [anchor], [chip], busyBelow)!;
        expect(box.y + box.height).toBeLessThanOrEqual(anchor.y);
    });

    it('gives up when every place would hide text, so the legend can take over', () => {
        const anchor = { x: 300, y: 200, width: 200, height: 40 };
        expect(placeBeside(frame, [anchor], [chip], () => 3)).toBeNull();
    });

    it('counts a chip over one word as hiding it, however clear the rest of the chip is', () => {
        const anchor = { x: 300, y: 200, width: 200, height: 40 };
        // One busy word under the chip's centred place below the anchor; above is clear.
        const word = { x: 390, y: 250, width: 20, height: 12 };
        const busyWord = (box: Box) => (overlaps(box, word) ? 3 : 0);
        const [box] = placeBeside(frame, [anchor], [chip], busyWord)!;
        expect(overlaps(box, word)).toBe(false);
    });

    it('does not put a chip a row away with a link between it and its anchor', () => {
        // The sign-in card: a line of links just above the anchor, a button above that, text below.
        const anchor = { x: 100, y: 300, width: 600, height: 36 };
        const link = { x: 100, y: 270, width: 600, height: 20 };
        const button = { x: 100, y: 200, width: 600, height: 40 };
        const textBelow = { x: 100, y: 340, width: 600, height: 60 };
        const busy = (box: Box) => ([link, button, textBelow].some((part) => overlaps(box, part)) ? 3 : 0);
        expect(placeBeside(frame, [anchor], [chip], busy)).toBeNull();
    });

    it('lines a chip up with an end of its anchor to step off the text beside it', () => {
        // A field whose help text runs from its left edge to past its centre.
        const anchor = { x: 100, y: 200, width: 600, height: 40 };
        const helpText = { x: 100, y: 246, width: 380, height: 24 };
        const busy = (box: Box) => (overlaps(box, helpText) ? 1 : 0);
        const [box] = placeBeside(frame, [anchor], [chip], busy)!;
        expect(box.y).toBe(anchor.y + anchor.height + 6);
        expect(box.x + box.width).toBe(anchor.x + anchor.width);
    });
});

describe('placeMarkers', () => {
    it('puts a marker beside its anchor when there is room', () => {
        const anchor = { x: 100, y: 100, width: 100, height: 40 };
        const [box] = placeMarkers(frame, [anchor], { width: 20, height: 20 });
        expect(overlaps(box, anchor)).toBe(false);
    });

    it('falls back to the anchor corner, inside the frame, when nothing is clear', () => {
        const anchor = { x: 0, y: 0, width: frame.width, height: frame.height };
        const [box] = placeMarkers(frame, [anchor], { width: 20, height: 20 });
        expect(within(box, frame)).toBe(true);
    });
});
