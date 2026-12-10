/**
 * The reason a rejected API call carried, read off the thrown value in one order
 * for every status arm.
 *
 * NSwag throws the parsed error body itself (not wrapped in ApiException) for a
 * response that declares a typed schema, so an RFC-7807 body arrives as the
 * thrown value: `detail` carries the reason and `title` only the status phrase,
 * which is why `detail` is read first. Without a typed schema NSwag throws an
 * ApiException whose `message` is its own boilerplate and whose body is left
 * unparsed, so that message is the last resort. `body.message` belongs to an
 * `HttpError` — the only other thing these catches can see, thrown by an
 * invalidated query's refresh — and is read first because a handler wrote it.
 *
 * That refresh runs inside the command's own `try`, so a write that succeeded
 * and a refresh that was then refused reject the caller with a reason belonging
 * to the read, not to the write: the arms cannot tell the two apart, and no
 * ordering here can.
 *
 * `body` names a local holding `parseErrorBody(err)` — the RFC-7807 fields
 * recovered from a body NSwag left unparsed (`#lib/api/error-body`). They sit
 * ahead of `message` because anything the server wrote beats NSwag's
 * boilerplate, and behind the parsed fields because those are the same fields
 * already decoded.
 */
const reason = (err: string, body: string) =>
  `${err}?.body?.message ?? ${err}?.detail ?? ${err}?.title ?? ` +
  `${body}?.detail ?? ${body}?.title ?? ${body}?.message ?? ${err}?.message`;

export default {
  openApiPath: './packages/api-client/src/openapi.json',
  outputDir: './packages/app/src/lib',
  remoteFunctionsOutput: 'api/generated',
  apiClientOutput: 'api/api-client.generated.ts',
  imports: {
    schemas: '@nocturne/api-client/schemas',
    apiTypes: '#lib/api/index.js',
    server: '#lib/api/remote-server.js',
  },
  nswagClientPath: '@nocturne/api-client',
  // Matches nswag.json: the client has no date reviver, so a date-time is the ISO
  // text the API sent, and is typed that way.
  dateTimeType: 'string',
  // Every generated schema `satisfies z.ZodType<Api.X>` (utils/generateZodSchemas).
  typedSchemas: true,
  errorHandling: {
    // `parseErrorBody` recovers the reason from an error body NSwag left unparsed;
    // both the 403 and 500 arms read it. `parseIssues` validates the structured
    // issues the 400/409 arm forwards, `parseFieldErrors` the per-field messages
    // it forwards, and `parseCode` the problem code the 400, 404, 409 and 429
    // arms forward. See `#lib/api/error-body`.
    imports: [
      `import { parseCode, parseErrorBody, parseFieldErrors, parseIssues } from '#lib/api/error-body.js';`,
    ],

    // The default redirects queries to /auth/login on 401. For a public share
    // host ({token}.share.{baseDomain}) the viewer is anonymous by design and has
    // no account to sign into — and the dashboard fetches categories the tenant
    // may not have shared, each 401ing — so the default bounces them to login
    // ("flash of dashboard, then redirect"). On a share host, surface 401 as a
    // normal error instead so unshared categories just fail their widget rather
    // than navigating away. A command or form throws error(401), since a command
    // may not redirect; the browser sends the person to sign in from there
    // (`createRemoteSignInFetch` in `#lib/api/auth-interceptor`).
    //
    // The redirect returns to the page the call was made from, taken from
    // `locals.signInAddress` (`signInAddressForRequest`).
    on401: (kind: string) =>
      kind === 'query'
        ? `const { locals } = getRequestEvent();\n` +
          `    if (locals.isShareHost) throw error(401, 'Unauthorized');\n` +
          `    throw redirect(302, locals.signInAddress())`
        : `throw error(401, 'Unauthorized')`,

    // Forward the server's actual error message for 403 so the FE can show
    // a meaningful reason (e.g. "Insufficient permissions for …") instead of
    // a bare "Forbidden".
    //
    // The refusal's `code` is forwarded beside the reason, so a page words a
    // `missing_scope` refusal itself instead of showing the server's English.
    // A `sign_in_required` code opens nothing here: a refused write opens the
    // sign-in prompt from its call site (`confirmIdentity.askAfterRefusal`).
    //
    // The generator emits this arm inside a block of its own, so it may declare
    // the locals the read order needs.
    on403:
      `const e403 = err as any;\n` +
      `      const b403 = parseErrorBody(e403);\n` +
      `      const c403 = parseCode(e403?.code) ?? b403?.code;\n` +
      `      throw error(403, ${reason('e403', 'b403')} ?? 'Forbidden', c403 ? { code: c403 } : {})`,

    // The default `on500` swallows every non-401/403 status as a 500 with a
    // generic message. Forward 400 (validation, e.g. cyclic alert_state
    // references) and 409 (resource conflict, e.g. revoking an already-redeemed
    // alert invite) with the server's response body so the FE can show a useful
    // message to the user. Falls through to a 500 with the extracted message
    // so the real error is still visible in dev.
    //
    // The status is read off the thrown value, so an error body must declare a
    // `status` of its own to reach these arms — a plain payload flattens to a
    // 500 no matter what the response said.
    //
    // 429 and 404 are forwarded too, and with a fixed reason rather than the
    // extracted message: an operation that declares no 429 gets NSwag's
    // own "status code was not expected" text, and a
    // missing resource is answered with either an empty body (`NotFound()`) or a
    // `detail` that echoes back the id it was handed ("Body weight record with
    // ID … not found") — neither is copy to put in front of a user, while the status is
    // what tells a caller "already gone"/"you were throttled" from "this failed".
    // `describeSubmitError` and `remoteErrorMessage` resolve the wording from
    // the status.
    //
    // Each of those four statuses also forwards a well-formed `code`, the stable
    // machine code a ProblemDetails carries as an extension, as `body.code`, so
    // the page can pick its own translated sentence for a status that has
    // several causes. On 404 and 429 it is the only thing taken from the body:
    // the `detail` beside it still never reaches the page.
    //
    // A 400 or 409 whose body holds ASP.NET's per-field `errors` map forwards it
    // as `body.fields` beside the flattened message, so a form can put each
    // message at its own field.
    //
    // A forwarded 404 reaches a query and a command differently, and both are
    // wanted: a query awaited by a page load renders the not-found page, while a
    // command or form rejects its caller with an `HttpError(404)` — SvelteKit
    // renders an error page only for a failed load, so a dialog still gets to
    // show its own "already gone" wording.
    //
    // Only the fallthrough logs (`logError`): a forwarded status is an answer
    // the page expects and handles, so logging it would put an error line in
    // the server log on every ordinary not-found.
    on500: (functionName: string, logError: string) =>
      `const e = err as any;\n` +
      `    const b = parseErrorBody(e);\n` +
      `    const errors = e?.errors ?? b?.errors;\n` +
      `    const flat = errors ? Object.entries(errors).map(([, v]: [string, any]) => Array.isArray(v) ? v.join(', ') : v).join('; ') : undefined;\n` +
      `    const message = flat ?? ${reason('e', 'b')};\n` +
      `    const issues = parseIssues(e?.issues) ?? b?.issues;\n` +
      `    const code = parseCode(e?.code) ?? b?.code;\n` +
      `    const coded = code ? { code } : {};\n` +
      `    const fields = parseFieldErrors(errors);\n` +
      `    if (status === 429) throw error(429, 'Too many requests', coded);\n` +
      `    if (status === 404) throw error(404, 'Not found', coded);\n` +
      `    if (status === 400 || status === 409) throw error(status, message ?? 'Request rejected', { ...(issues ? { issues } : {}), ...(fields ? { fields } : {}), ...coded });\n` +
      `    ${logError};\n` +
      `    throw error(500, message ?? 'Failed to ${functionName}')`,
  },
};
