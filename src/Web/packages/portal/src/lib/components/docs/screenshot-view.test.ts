import { describe, expect, it } from 'vitest';
import { clampPan, fitZoom, MAX_ZOOM, panBy, trueSize, zoomAt } from './screenshot-view';

const stage = { width: 1000, height: 800 };

describe('trueSize', () => {
    it('divides a capture by the pixel ratio it was taken at', () => {
        expect(trueSize({ width: 480, height: 172 }, 2)).toEqual({ width: 240, height: 86 });
    });
});

describe('fitZoom', () => {
    it('never enlarges a screenshot that already fits past its true size', () => {
        expect(fitZoom({ width: 240, height: 86 }, stage)).toBe(1);
    });

    it('shrinks a screenshot larger than the stage until all of it shows', () => {
        const zoom = fitZoom({ width: 1440, height: 900 }, stage);
        expect(1440 * zoom).toBeLessThanOrEqual(stage.width);
        expect(900 * zoom).toBeLessThanOrEqual(stage.height);
        expect(zoom).toBeCloseTo((1000 - 64) / 1440);
    });
});

describe('clampPan', () => {
    it('centres a screenshot smaller than the stage', () => {
        expect(clampPan({ zoom: 1, x: 300, y: -200 }, { width: 400, height: 300 }, stage)).toEqual({
            zoom: 1,
            x: 0,
            y: 0,
        });
    });

    it('stops an edge of a larger screenshot at the edge of the stage', () => {
        const view = clampPan({ zoom: 2, x: 5000, y: -5000 }, { width: 1440, height: 900 }, stage);
        expect(view.x).toBe((2880 - 1000) / 2);
        expect(view.y).toBe(-(1800 - 800) / 2);
    });
});

describe('zoomAt', () => {
    const image = { width: 1440, height: 900 };

    it('keeps the point under the pointer in place', () => {
        const before = { zoom: 1, x: 0, y: 0 };
        const focus = { x: 200, y: 100 };
        const after = zoomAt(before, 2, focus, image, stage);
        const imagePoint = (view: typeof before) => ({
            x: (focus.x - view.x) / view.zoom,
            y: (focus.y - view.y) / view.zoom,
        });
        expect(imagePoint(after)).toEqual(imagePoint(before));
    });

    it('stops at the largest zoom', () => {
        expect(zoomAt({ zoom: 3, x: 0, y: 0 }, 100, { x: 0, y: 0 }, image, stage).zoom).toBe(MAX_ZOOM);
    });
});

describe('panBy', () => {
    it('moves a screenshot larger than the stage', () => {
        expect(panBy({ zoom: 1, x: 0, y: 0 }, { x: -50, y: 20 }, { width: 1440, height: 900 }, stage)).toEqual({
            zoom: 1,
            x: -50,
            y: 20,
        });
    });
});
