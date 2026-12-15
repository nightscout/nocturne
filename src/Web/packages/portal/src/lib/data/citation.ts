import type { Reference } from "./references.js";

export interface Citation {
  names: string;
  year: number;
  href: string;
}

export function citationOf(reference: Reference): Citation {
  const [first, second] = reference.authors;
  let names = first;
  if (reference.moreAuthors) names = `${first} et al.`;
  else if (second !== undefined) names = `${first} and ${second}`;
  return {
    names,
    year: reference.year,
    href: `https://doi.org/${reference.doi}`,
  };
}
