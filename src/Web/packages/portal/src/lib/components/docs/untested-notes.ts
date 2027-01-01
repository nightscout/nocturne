/**
 * What the docs do not say: that nobody tried, checked or knows something. Such a gap goes into an
 * issue with the label `get-involved`, and the docs say what a person should do or expect.
 */
const UNTESTED = [
  /\b(?:nobody|no[ -]one|none of us)\b[\w ]{0,25}\b(?:tried|tested|checked|verified|confirmed|know|knows|knew)\b/gi,
  /\b(?:not|never|hasn['’]t|haven['’]t|isn['’]t|wasn['’]t)\b[\w ]{0,15}\b(?:tried|tested|checked|verified|confirmed|known)\b[\w ]{0,15}\b(?:yet|so far)\b/gi,
  /\bnot yet\b[\w ]{0,10}\b(?:tried|tested|checked|verified|confirmed|known)\b/gi,
  /\b(?:not|never)\b[\w ]{0,10}\b(?:tried|tested) (?:on|with|for|in|there)\b/gi,
  /\b(?:untested|untried)\b/gi,
  /\bwe (?:do not|don['’]t) (?:yet )?know\b/gi,
  // An alert can go out again when it is not known if a message arrived. The docs can say that.
  /(?<!\bwhen )\b(?:it is|it['’]s) (?:not known|unknown|unclear)\b/gi,
];

/** The places in a text that say so, whatever its line breaks and its markdown. */
export function untestedNotes(text: string): string[] {
  const line = text.replace(/[*_`]/g, "").replace(/\s+/g, " ");
  return UNTESTED.flatMap((pattern) => line.match(pattern) ?? []);
}
