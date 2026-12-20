import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createDocsSite, DocsMenu } from './site.svelte.js';

beforeEach(() => {
  const values = new Map<string, string>();
  vi.stubGlobal('localStorage', {
    getItem: (key: string) => values.get(key) ?? null,
    setItem: (key: string, value: string) => void values.set(key, value),
    removeItem: (key: string) => void values.delete(key),
  });
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('docsSite', () => {
  it('keeps the domain under the key the installation guides used', () => {
    createDocsSite(new DocsMenu()).set('example.com');
    expect(localStorage.getItem('nocturne-docs:install-domain')).toBe('example.com');
  });

  it('opens the docs menu to reach the field', async () => {
    const menu = new DocsMenu();
    const site = createDocsSite(menu);

    await site.focus();

    expect(menu.open).toBe(true);
  });
});
