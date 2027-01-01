/**
 * What the docs do not say: that nobody tried, checked or knows something. Such a gap goes into an
 * issue with the label `get-involved`, and the docs say what a person should do or expect.
 */
const UNTESTED = [
  /\b(?:nobody|no[ -]one|none of us)\b[\w ,]{0,25}\b(?:try|tried|tested|checked|verified|confirmed|run it|ran it)\b/gi,
  /\b(?:nobody|no[ -]one|none of us)\b[\w ,]{0,15}\b(?:knows?|knew|can say|can tell)\b[\w ,]{0,10}\b(?:if|whether|yet|how|that|which|what)\b/gi,
  /\b(?:not|never|hasn['’]t|haven['’]t|isn['’]t|wasn['’]t)\b(?: yet)?(?: been)? (?:tried|tested)\b/gi,
  /\bwe (?:did not|didn['’]t|do not|don['’]t|have not|haven['’]t|could not|couldn['’]t|cannot|can['’]t)\b[\w ]{0,10}\b(?:check|checked|verify|verified|confirm|confirmed|know|known|test|try)\b/gi,
  /\b(?:it|this) (?:has not been|was not|is not) (?:yet )?(?:checked|verified|confirmed) (?:yet|so far)\b/gi,
  /\b(?:untested|untried)\b/gi,
  // An alert can go out again when it is not known if a message arrived. The docs can say that.
  /(?<!\bwhen )\b(?:it is|it['’]s) (?:not known|not yet known|unknown|unclear)\b/gi,
];

const COMMENTS = [/<!--[\s\S]*?-->/g, /\/\*[\s\S]*?\*\//g, /(?<!:)\/\/.*/g];

/**
 * The places in a source that say so, outside its comments, whatever its line breaks and its
 * markdown.
 */
export function untestedNotes(source: string): string[] {
  const text = COMMENTS.reduce((rest, comment) => rest.replace(comment, ""), source)
    .replace(/[*_`]/g, "")
    .replace(/\s+/g, " ");
  return UNTESTED.flatMap((pattern) => text.match(pattern) ?? []);
}
