import { describe, expect, it } from 'vitest';
import { detailFromPixels } from './detail-map';

/** A 4 by 4 image, flat white but for a black pixel in its top left quarter. */
function pixels(): Uint8ClampedArray {
    const data = new Uint8ClampedArray(4 * 4 * 4).fill(255);
    data.set([0, 0, 0, 255], (1 * 4 + 1) * 4);
    return data;
}

describe('detailFromPixels', () => {
    it('finds detail where the brightness changes and none in a flat part', () => {
        const map = detailFromPixels(pixels(), 4, 4);
        expect(map.at(0, 0, 0.5, 0.5)).toBeGreaterThan(0);
        expect(map.at(0.5, 0.5, 0.5, 0.5)).toBe(0);
    });

    it('answers 0 for an empty rectangle and for a flat image', () => {
        const map = detailFromPixels(pixels(), 4, 4);
        expect(map.at(0.5, 0.5, 0, 0)).toBe(0);
        expect(detailFromPixels(new Uint8ClampedArray(64).fill(255), 4, 4).at(0, 0, 1, 1)).toBe(0);
    });
});
