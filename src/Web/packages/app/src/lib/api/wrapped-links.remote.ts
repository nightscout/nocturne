import { form, getRequestEvent } from "$app/server";
import { error, isHttpError } from "@sveltejs/kit";
import { WrappedLinkProblem, WrappedSlideKind, type WrappedLinkDto } from "@nocturne/api-client";
import { getLinks } from "#lib/api/generated/wrappedLinks.generated.remote.js";
import { errorStatus } from "#lib/forms/submit-error.js";
import { parseCode, parseErrorBody } from "./error-body";

/**
 * The share dialog's upload: what the link serves and the two images the browser drew. A type alias
 * (not an interface) so it satisfies the RemoteFormInput index constraint.
 */
type WrappedLinkFormInput = {
  kind: string;
  year: string;
  slideKind?: string;
  /** The 4:5 card, 1080 x 1350. */
  card: File;
  /** The link preview, 1200 x 630. */
  preview: File;
};

const SLIDE_KINDS: ReadonlySet<string> = new Set<string>(Object.values(WrappedSlideKind));

function isSlideKind(value: string): value is WrappedSlideKind {
  return SLIDE_KINDS.has(value);
}

/** Files arrive as SvelteKit's lazy proxies; undici's multipart encoder needs real ones. */
async function materialise(file: File | undefined): Promise<File> {
  if (!file || typeof file.arrayBuffer !== "function") throw error(400, "An image is missing.");
  return new File([await file.arrayBuffer()], file.name || "card.png", { type: "image/png" });
}

/** A string field of a problem body NSwag threw, parsed or not. */
function field(err: unknown, name: "detail" | "title"): string | undefined {
  if (!err || typeof err !== "object" || !(name in err)) return undefined;
  const value: unknown = Reflect.get(err, name);
  return typeof value === "string" ? value : undefined;
}

/**
 * The refusal of a create as the generated remotes forward one: the status, and the problem's
 * `code` beside the server's reason, so the dialog words each code itself.
 */
function refused(err: unknown): never {
  const status = errorStatus(err);
  if (status === 401) getRequestEvent().locals.answerUnauthorizedCommand();
  const body = parseErrorBody(err);
  const code =
    parseCode(err && typeof err === "object" && "code" in err ? err.code : undefined) ?? body?.code;
  const coded = code ? { code } : {};
  const reason = field(err, "detail") ?? field(err, "title") ?? body?.detail ?? body?.title;
  if (status === 403) throw error(403, reason ?? "Forbidden", coded);
  if (status === 404) throw error(404, "Not found", coded);
  if (status === 429) throw error(429, "Too many requests", coded);
  // The server refuses a request over its size limit before the action reads it, with no code.
  if (status === 413)
    throw error(413, reason ?? "Request rejected", {
      code: code ?? WrappedLinkProblem.InvalidImage,
    });
  if (status === 400 || status === 409) throw error(status, reason ?? "Request rejected", coded);
  console.error("Failed to make a year in review link:", status);
  throw error(500, "Failed to make the link");
}

/**
 * Make a public link to the caller's story or to one slide's card, or get the caller's link to it
 * that still works.
 *
 * A `form` remote because it carries the images the browser drew: a command's arguments are
 * devalue-serialised, which cannot hold a File. The generated remotes cannot model the endpoint's
 * two files, so it calls the NSwag client.
 */
export const createWrappedLink = form(
  "unchecked",
  async (data: WrappedLinkFormInput): Promise<WrappedLinkDto> => {
    const year = Number(data.year);
    if (!Number.isInteger(year)) throw error(400, "The year is not valid.");
    const card = { data: await materialise(data.card), fileName: "card.png" };
    const preview = { data: await materialise(data.preview), fileName: "preview.png" };
    const { apiClient } = getRequestEvent().locals;

    let link: WrappedLinkDto;
    try {
      if (data.kind === "story") {
        link = await apiClient.wrappedLinks.createStoryLink(year, card, preview);
      } else if (data.kind === "card" && data.slideKind && isSlideKind(data.slideKind)) {
        link = await apiClient.wrappedLinks.createCardLink(year, data.slideKind, card, preview);
      } else {
        throw error(400, "The link kind is not valid.");
      }
    } catch (err) {
      if (isHttpError(err)) throw err;
      refused(err);
    }

    await getLinks()
      .refresh()
      .catch(() => undefined);
    return link;
  }
);
