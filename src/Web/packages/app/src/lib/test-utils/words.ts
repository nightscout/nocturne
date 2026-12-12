/**
 * A matcher for rendered text that ignores where the markup breaks a line: the words are matched in
 * order, with any whitespace between them.
 */
export function words(text: string, flags?: string): RegExp {
  const escaped = text
    .trim()
    .split(/\s+/)
    .map((word) => word.replace(/[.*+?^${}()|[\]\\]/g, "\\$&"));
  return new RegExp(escaped.join("\\s+"), flags);
}

/** Text with every run of whitespace collapsed to one space, as a browser shows it. */
export function collapsed(text: string | null | undefined): string {
  return (text ?? "").replace(/\s+/g, " ").trim();
}
