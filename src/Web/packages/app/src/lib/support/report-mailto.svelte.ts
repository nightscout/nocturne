/** Some mail apps and Windows cut or drop a longer link. */
const MAX_LINK_LENGTH = 2000;

function link(address: string, subject: string, body: string): string {
  // Mail apps expect CRLF line breaks in a mailto body (RFC 6068).
  const lines = body.replace(/\r?\n/g, "\r\n");
  const to = encodeURIComponent(address).replaceAll("%40", "@");
  return `mailto:${to}?subject=${encodeURIComponent(subject)}&body=${encodeURIComponent(lines)}`;
}

/**
 * A link that opens an email with the report in it. A report too long for a link leaves a line that
 * says to paste it, so the caller copies the report too.
 */
export function reportMailto(address: string, title: string, report: string): string {
  const full = link(address, title, report);
  return full.length <= MAX_LINK_LENGTH
    ? full
    : link(address, title.slice(0, 100), "Paste the copied report here.");
}
