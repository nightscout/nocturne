/** Some mail apps and Windows cut or drop a longer link. */
const MAX_LINK_LENGTH = 2000;

/** The encoder throws on half of a character pair, which a length limit can leave at the end. */
function encode(text: string): string {
  return encodeURIComponent(text.replace(/\p{Surrogate}/gu, "\uFFFD"));
}

function link(address: string, subject: string, body: string): string {
  // Mail apps expect CRLF line breaks in a mailto body (RFC 6068).
  const lines = body.replace(/\r?\n/g, "\r\n");
  const to = encode(address).replaceAll("%40", "@");
  return `mailto:${to}?subject=${encode(subject)}&body=${encode(lines)}`;
}

/**
 * A link that opens an email with the report in it. A report too long for a link leaves a line that
 * says to paste it, so the caller copies the report too.
 */
export function reportMailto(address: string, title: string, report: string): string {
  const full = link(address, title, report);
  return full.length <= MAX_LINK_LENGTH
    ? full
    : link(address, Array.from(title).slice(0, 100).join(""), "Paste the copied report here.");
}
