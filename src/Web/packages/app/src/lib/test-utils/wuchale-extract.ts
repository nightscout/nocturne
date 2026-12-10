import ts from "typescript";

/**
 * Wuchale's default script heuristic: a string is extracted when it has a
 * letter, starts with an upper-case letter (or, for a template, with a
 * placeholder followed by words), and is not all capitals.
 */
export function extractable(
  text: string,
  startsWithPlaceholder: boolean
): boolean {
  if (!/\p{L}/u.test(text)) return false;
  if (/^([A-Z]|\P{L})+$/u.test(text)) return false;
  if (startsWithPlaceholder) return /\s\p{L}/u.test(text);
  return !/[a-z]|\P{L}/u.test(text[0]);
}

/** The comments before a node, trimmed of their markers. */
export function directives(node: ts.Node, file: ts.SourceFile): string[] {
  const trivia = file.text.slice(node.getFullStart(), node.getStart(file));
  return [...trivia.matchAll(/\/\/(.*)|\/\*([\s\S]*?)\*\//g)].map((match) =>
    (match[1] ?? match[2]).trim()
  );
}
