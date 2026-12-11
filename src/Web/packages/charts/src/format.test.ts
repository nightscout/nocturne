import { describe, expect, it } from 'vitest';
import { glucoseEdges } from './format.js';

describe('glucoseEdges', () => {
	it('keeps the fixed digit on both edges of a mmol/L range', () => {
		expect(glucoseEdges(54, 180, 'mmol', 'en-US')).toBe('3.0–10.0');
	});

	it('writes whole mg/dL edges', () => {
		expect(glucoseEdges(70, 180, 'mg/dl', 'en-US')).toBe('70–180');
	});

	it('writes the decimal mark of the locale', () => {
		expect(glucoseEdges(70, 180, 'mmol', 'de-DE')).toBe('3,9–10,0');
	});
});
