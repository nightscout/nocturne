import { readdirSync, readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import Cite from '../components/docs/Cite.svelte';
import { citationOf } from './citation.js';
import { REFERENCES, type Reference } from './references.js';

const entries = Object.entries(REFERENCES) as [string, Reference][];

describe('REFERENCES', () => {
  it.each(entries)('%s is keyed by its first author surname and year', (key, reference) => {
    const stem = `${reference.authors[0].toLowerCase()}${reference.year}`;
    expect(key).toMatch(new RegExp(`^${stem}[a-z]?$`));
  });

  it.each(entries)('%s has a DOI', (_key, reference) => {
    expect(reference.doi).toMatch(/^10\.\d{4,9}\/\S+$/);
  });

  it('holds no key twice', () => {
    expect(new Set(entries.map(([key]) => key)).size).toBe(entries.length);
  });
});

const base = {
  year: 2001,
  title: 'T',
  journal: 'J',
  volume: '1',
  issue: '1',
  pages: '1-2',
  doi: '10.1000/abc',
} as const;

describe('citationOf', () => {
  it('names one author alone', () => {
    const citation = citationOf({ ...base, authors: ['Smith'], moreAuthors: false });
    expect(citation.names).toBe('Smith');
  });

  it('joins two authors with "and"', () => {
    const citation = citationOf({ ...base, authors: ['Smith', 'Jones'], moreAuthors: false });
    expect(citation.names).toBe('Smith and Jones');
  });

  it('names only the first of many authors, with "et al."', () => {
    const citation = citationOf({ ...base, authors: ['Smith'], moreAuthors: true });
    expect(citation.names).toBe('Smith et al.');
  });

  it('keeps "et al." when two authors are listed but there are more', () => {
    const citation = citationOf({ ...base, authors: ['Smith', 'Jones'], moreAuthors: true });
    expect(citation.names).toBe('Smith et al.');
  });

  it('links the year to the DOI', () => {
    const citation = citationOf({ ...base, authors: ['Smith'], moreAuthors: false });
    expect(citation.year).toBe(2001);
    expect(citation.href).toBe('https://doi.org/10.1000/abc');
  });
});

describe('Cite', () => {
  it('renders the surname, "et al." and the year linked to the DOI, with no stray space', () => {
    const { body } = render(Cite, { props: { id: 'battelino2019' } });
    expect(body).toContain(
      `Battelino et al. (<a href="https://doi.org/10.2337/dci19-0028" title="${REFERENCES.battelino2019.title}">2019</a>)`,
    );
  });

  it('throws for an id that is not in the bibliography', () => {
    expect(() => render(Cite, { props: { id: 'nobody1999' as never } }).body).toThrow(
      'Reference "nobody1999" is not in references.ts',
    );
  });

  it('puts the title on the link', () => {
    const { body } = render(Cite, { props: { id: 'nathan2008' } });
    expect(body).toContain(`title="${REFERENCES.nathan2008.title}"`);
  });
});

const CITE_ID = /<Cite\b[^>]*?\bid=(?:"([^"]*)"|'([^']*)'|\{\s*(?:"([^"]*)"|'([^']*)')\s*\})/g;

function citedIds(text: string): string[] {
  return [...text.matchAll(CITE_ID)].map((match) => match.slice(1).find((id) => id !== undefined)!);
}

describe('citedIds', () => {
  it('reads a double-quoted id', () => {
    expect(citedIds('a <Cite id="x" /> b')).toEqual(['x']);
  });

  it('reads a single-quoted id', () => {
    expect(citedIds("a <Cite id='x' /> b")).toEqual(['x']);
  });

  it('reads an id in braces', () => {
    expect(citedIds('a <Cite id={"x"} /> b')).toEqual(['x']);
    expect(citedIds("a <Cite id={ 'x' } /> b")).toEqual(['x']);
  });

  it('reads an id that follows another attribute', () => {
    expect(citedIds('a <Cite class="c" id="x" /> b')).toEqual(['x']);
  });

  it('reads every cite in a text, across lines', () => {
    expect(citedIds('<Cite id="a" /> and\n<Cite\n  id="b"\n/>')).toEqual(['a', 'b']);
  });

  it('ignores other components and attributes that end in id', () => {
    expect(citedIds('<Video id="v" /> <Cite pid="p" />')).toEqual([]);
  });
});

const docsRoot = fileURLToPath(new URL('../../content/docs', import.meta.url));
const cited = readdirSync(docsRoot, { recursive: true, encoding: 'utf8' })
  .filter((file) => file.endsWith('.svx'))
  .flatMap((file) =>
    citedIds(readFileSync(`${docsRoot}/${file}`, 'utf8')).map((id) => ({ file, id })),
  );

describe('docs pages', () => {
  it('cite only keys that exist, which type checking does not cover in a page', () => {
    expect(cited.length).toBeGreaterThan(0);
    const unknown = cited.filter(({ id }) => !(id in REFERENCES));
    expect(unknown).toEqual([]);
  });

  it('cite every reference at least once', () => {
    const ids = new Set(cited.map(({ id }) => id));
    expect(Object.keys(REFERENCES).filter((key) => !ids.has(key))).toEqual([]);
  });
});
