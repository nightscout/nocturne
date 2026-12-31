import type { RustValidationIssue } from "@nocturne/api-client";

/** The fields of an error body a status arm can route on. */
export interface ParsedErrorBody {
  /**
   * The sentence written for a person: RFC 7807 `detail`, or RFC 6749 `error_description` from an
   * OAuth endpoint, which fills the same role.
   */
  detail?: string;
  /** RFC 7807 `title`, usually only the status phrase. */
  title?: string;
  /** Carried instead of `detail` by a typed payload that declares its own status. */
  message?: string;
  /** ASP.NET's per-field validation map. */
  errors?: Record<string, unknown>;
  /** The structured validation issues, when the body carries a well-formed set. */
  issues?: RustValidationIssue[];
  /** The stable machine code of the problem, when the body carries a well-formed one. */
  code?: string;
  /** How many people the refused change affects, when the body counts them. */
  affectedUserCount?: number;
  /** The scopes the caller lacks, when a refusal names them. */
  scopes?: string[];
  /** The private addresses the request has to approve, when a refusal names them. */
  origins?: string[];
}

/**
 * Reads back the error body NSwag left unparsed on a thrown `ApiException`.
 *
 * NSwag parses an error response only for a status the operation declares a `ProducesResponseType`
 * for, and throws the parsed body itself. For any other status it throws an `ApiException` whose
 * `message` is its own boilerplate and whose `response` holds the raw body text, parsed by nothing
 * — so a curated refusal on an undeclared status carries its reason in that string and nowhere
 * else.
 *
 * Every field is checked rather than cast, because what arrives is whatever the far end sent: an
 * `errors` that is a string would otherwise flatten to one character per field and be shown to
 * someone as their validation failure.
 */
export function parseErrorBody(err: unknown): ParsedErrorBody | undefined {
  if (!err || typeof err !== "object" || !("response" in err)) return undefined;

  const { response } = err;
  if (typeof response !== "string" || response.trim() === "") return undefined;

  let parsed: unknown;
  try {
    parsed = JSON.parse(response);
  } catch {
    return undefined;
  }

  if (!isPlainObject(parsed)) return undefined;

  return {
    detail: sentence(parsed.detail) ?? sentence(parsed.error_description),
    title: sentence(parsed.title),
    message: sentence(parsed.message),
    errors: isPlainObject(parsed.errors) ? parsed.errors : undefined,
    issues: parseIssues(parsed.issues),
    code: parseCode(parsed.code),
    affectedUserCount: wholeNumber(parsed.affectedUserCount),
    scopes: parseScopes(parsed.scopes),
    origins: parseOrigins(parsed.origins),
  };
}

/**
 * The problem code a body carries: lower snake_case, the shape the API's codes are written in.
 * Anything else is dropped, so a caller maps only a value it can match against a constant.
 */
export function parseCode(value: unknown): string | undefined {
  return typeof value === "string" && PROBLEM_CODE.test(value) ? value : undefined;
}

const PROBLEM_CODE = /^[a-z0-9_]+$/;

/**
 * The scopes a refusal names, when it is a list of names and not empty. A page matches each to its
 * label.
 */
export function parseScopes(value: unknown): string[] | undefined {
  return names(value);
}

/**
 * The private addresses a refusal says the request has to approve, each a scheme, host and port,
 * when it is a list of texts and not empty.
 */
export function parseOrigins(value: unknown): string[] | undefined {
  return names(value);
}

function names(value: unknown): string[] | undefined {
  return Array.isArray(value) && value.length > 0 && value.every((name) => typeof name === "string")
    ? value
    : undefined;
}

/**
 * The structured issues a body carries, when every entry has the shape one declares. Anything else
 * is dropped rather than handed on as an issue the caller would index into blindly.
 */
export function parseIssues(value: unknown): RustValidationIssue[] | undefined {
  if (!Array.isArray(value) || !value.every(isValidationIssue)) return undefined;
  return value;
}

/**
 * ASP.NET's per-field validation map, when it is one: each field's messages as a list of sentences.
 * A field whose value is anything else is dropped, and so is a map that leaves no field.
 */
export function parseFieldErrors(value: unknown): Record<string, string[]> | undefined {
  if (!isPlainObject(value)) return undefined;

  const fields: Record<string, string[]> = {};
  for (const [field, messages] of Object.entries(value)) {
    const sentences = (Array.isArray(messages) ? messages : [messages]).flatMap(
      (message) => sentence(message) ?? []
    );
    if (sentences.length > 0) fields[field] = sentences;
  }
  return Object.keys(fields).length > 0 ? fields : undefined;
}

function isValidationIssue(value: unknown): value is RustValidationIssue {
  if (!isPlainObject(value)) return false;

  return (
    typeof value.scope === "string" &&
    typeof value.path === "string" &&
    typeof value.reason === "string" &&
    (value.field === null || value.field === undefined || typeof value.field === "string")
  );
}

function isPlainObject(value: unknown): value is Record<string, unknown> {
  return !!value && typeof value === "object" && !Array.isArray(value);
}

function sentence(value: unknown): string | undefined {
  return typeof value === "string" && value.trim() !== "" ? value : undefined;
}

function wholeNumber(value: unknown): number | undefined {
  return typeof value === "number" && Number.isInteger(value) ? value : undefined;
}
