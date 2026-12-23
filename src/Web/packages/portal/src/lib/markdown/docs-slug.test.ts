import { describe, expect, it } from 'vitest';
import { docsSlug } from './docs-slug.js';

describe('docsSlug', () => {
  it.each([
    ['index.svx', 'overview'],
    ['bots/index.svx', 'bots'],
    ['alerts/testing.svx', 'alerts/testing'],
  ])('serves %j at %j', (path, expected) => {
    expect(docsSlug(path)).toBe(expected);
  });
});
