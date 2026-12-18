import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { docsPageSlug, normaliseSite, siteUrl } from './site-address.js';
import { DocsMenu, DocsSite } from './site.svelte.js';

const KEY = 'nocturne-docs:install-domain';

function memoryStorage(): Storage {
  const values = new Map<string, string>();
  return {
    getItem: (key) => values.get(key) ?? null,
    setItem: (key, value) => void values.set(key, value),
    removeItem: (key) => void values.delete(key),
    clear: () => values.clear(),
    key: () => null,
    get length() {
      return values.size;
    },
  };
}

beforeEach(() => {
  vi.stubGlobal('localStorage', memoryStorage());
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('normaliseSite', () => {
  it.each([
    ['  Example.COM ', 'example.com'],
    ['https://rhys.nocturne.run/reports/agp?x=1', 'rhys.nocturne.run'],
    ['http://example.com.', 'example.com'],
    ['example.com#top', 'example.com'],
    ['example.com:8443', 'example.com:8443'],
  ])('reads %j as %j', (value, expected) => {
    expect(normaliseSite(value)).toBe(expected);
  });
});

describe('siteUrl', () => {
  it('tags the address with the docs page', () => {
    expect(siteUrl('example.com', '/settings/connectors', 'link', 'installation/lost-env-file')).toBe(
      'https://example.com/settings/connectors?utm_source=docs&utm_medium=link&utm_content=installation%2Flost-env-file',
    );
  });

  it('keeps a query the path has', () => {
    expect(siteUrl('example.com', 'alerts?tab=1', 'markdown', 'alerts')).toBe(
      'https://example.com/alerts?tab=1&utm_source=docs&utm_medium=markdown&utm_content=alerts',
    );
  });
});

describe('docsPageSlug', () => {
  it.each([
    ['/docs', '/docs', 'overview'],
    ['/docs/', '/docs', 'overview'],
    ['/docs/installation/move-server', '/docs', 'installation/move-server'],
    ['/nocturne/docs/alerts/', '/nocturne/docs', 'alerts'],
  ])('reads %j under %j as %j', (pathname, root, expected) => {
    expect(docsPageSlug(pathname, root)).toBe(expected);
  });
});

describe('DocsSite', () => {
  const site = () => new DocsSite(new DocsMenu());

  it('has no host until the reader gives a valid domain', () => {
    const s = site();
    expect(s.host).toBeNull();
    expect(s.shown).toBe('nocturne.example.com');

    s.set('https://Rhys.Nocturne.run/');
    expect(s.host).toBe('rhys.nocturne.run');
    expect(s.shown).toBe('rhys.nocturne.run');
    expect(s.shownPattern).toBe('rhys[.]nocturne[.]run');
  });

  it('keeps a valid domain for a later visit, and never an invalid one', () => {
    site().set('example.com');
    site().set('example.com:8443');
    expect(localStorage.getItem(KEY)).toBe('example.com');

    const later = site();
    later.start();
    expect(later.host).toBe('example.com');
  });

  it('forgets the domain when cleared', () => {
    const s = site();
    s.set('example.com');
    s.clear();

    expect(s.input).toBe('');
    expect(s.host).toBeNull();
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it('forgets the domain when the field is emptied', () => {
    const s = site();
    s.set('example.com');
    s.set('  ');
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it('adds UTM parameters only to the reader site', () => {
    const s = site();
    expect(s.url('/alerts', 'link', 'alerts')).toBe('https://nocturne.example.com/alerts');

    s.set('example.com');
    expect(s.url('/alerts', 'link', 'alerts')).toBe(
      'https://example.com/alerts?utm_source=docs&utm_medium=link&utm_content=alerts',
    );
  });

  it('opens the docs menu and puts the cursor in the field', async () => {
    const menu = new DocsMenu();
    const s = new DocsSite(menu);
    const focus = vi.fn();
    s.field = { focus } as unknown as HTMLInputElement;

    await s.focus();

    expect(menu.open).toBe(true);
    expect(focus).toHaveBeenCalledOnce();
  });

  it('works when the browser blocks storage', () => {
    vi.stubGlobal('localStorage', {
      getItem: () => {
        throw new Error('blocked');
      },
      setItem: () => {
        throw new Error('blocked');
      },
      removeItem: () => {
        throw new Error('blocked');
      },
    });
    const s = site();

    expect(() => s.start()).not.toThrow();
    expect(() => s.set('example.com')).not.toThrow();
    expect(() => s.clear()).not.toThrow();
  });
});
