import type { RequestEvent } from "@sveltejs/kit";

const REMOTE_CALL = /^\/_app\/remote\/[^/]+\/([^/]+)$/;

/**
 * The commands that change nothing, by name. A call's address holds a hash of its module and not
 * the module, so no other remote function may have one of these names; a test holds that.
 */
export const READ_ONLY_COMMANDS: ReadonlySet<string> = new Set(["readSummary"]);

/**
 * Whether a request may change what the API answers about its session. Reads the path from
 * `request.url`: on a remote call SvelteKit sets `event.url` from a header the client sends.
 */
export function mayWrite({
  request,
  isRemoteRequest,
}: Pick<RequestEvent, "request" | "isRemoteRequest">): boolean {
  if (request.method === "GET" || request.method === "HEAD") return false;
  const command = isRemoteRequest
    ? REMOTE_CALL.exec(new URL(request.url).pathname)?.[1]
    : undefined;
  return command === undefined || !READ_ONLY_COMMANDS.has(command);
}
