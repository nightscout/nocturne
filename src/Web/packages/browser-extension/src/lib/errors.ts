import { serverError } from "./api-errors";
import { NotLinkedError } from "./session";

/**
 * The request got no answer: the network failed, or the deadline of a data read or a token refresh
 * passed.
 */
function siteDidNotAnswer(error: unknown): boolean {
  return (
    error instanceof TypeError || (error instanceof DOMException && error.name === "TimeoutError")
  );
}

/** One line for the person: what failed, in the server's words when it gave some. */
export function describeError(error: unknown): string {
  if (error instanceof NotLinkedError) return error.message;
  const answer = serverError(error);
  if (answer) {
    const body = answer.body;
    const detail = body?.detail ?? body?.title ?? body?.error_description ?? body?.message;
    if (typeof detail === "string" && detail) return detail;
    if (answer.status === 403) return "Your access to this site does not allow this.";
    if (answer.status === 404) return "This item is no longer on the site.";
    if (answer.status !== null) return `The site answered with an error (${answer.status}).`;
    return "The site answered with an error.";
  }
  if (siteDidNotAnswer(error)) return "Could not reach the site. Check the connection.";
  if (error instanceof Error && error.message) return error.message;
  return "Something went wrong.";
}
