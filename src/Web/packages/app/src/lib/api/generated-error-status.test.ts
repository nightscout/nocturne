import { existsSync, readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, it, expect } from "vitest";
import { error, isHttpError } from "@sveltejs/kit";
import config from "@nocturne/web-test-sources/remote-codegen-config";
import {
  describeSubmitError,
  errorAffectedUserCount,
  errorCode,
  errorFields,
  errorIssues,
  errorMessage,
  errorOrigins,
  errorStatus,
} from "../forms/submit-error";
import { missingItemError, rateLimitedError } from "../forms/submit-messages.svelte";
import { remoteErrorMessage } from "./remote-error";
import { isApiOutage } from "#lib/api/api-outage.js";
import { compileArm } from "#lib/test-utils/compile-arm.js";
import { signInLocals } from "#lib/test-utils/sign-in-locals.js";
import {
  parseCode,
  parseErrorBody,
  parseFieldErrors,
  parseIssues,
  parseOrigins,
} from "./error-body";
import {
  EmailConfirmationClient,
  TotpSetupFailure,
  type ReferencingRulesResponse,
} from "@nocturne/api-client";
import {
  describeTotpSetupError,
  describeTotpSetupStartError,
  totpSetupFallback,
  totpSetupStartFallback,
} from "../components/account/totp-errors.svelte";

type FlattenArm = (
  err: unknown,
  status: unknown,
  error: typeof import("@sveltejs/kit").error,
  parseErrorBody: typeof import("./error-body").parseErrorBody,
  parseIssues: typeof import("./error-body").parseIssues,
  parseCode: typeof import("./error-body").parseCode,
  parseFieldErrors: typeof import("./error-body").parseFieldErrors,
  parseOrigins: typeof import("./error-body").parseOrigins,
  logged: unknown[]
) => never;

const flatten = await compileArm<FlattenArm>(
  "err, status, error, parseErrorBody, parseIssues, parseCode, parseFieldErrors, parseOrigins, logged",
  config.errorHandling.on500("get invite info", "logged.push(status)")
);

/**
 * What a failed API call looks like by the time a page sees it.
 *
 * Every generated remote function ends in the catch block openapi-remote-codegen writes: the status
 * is read off the thrown value, 401 and 403 get a line each, and everything else falls to
 * {@link config.errorHandling.on500}, which is ours. A 5xx or a failure with no status is flattened
 * to a 500 and never reaches the browser, so a page that got one cannot tell "you were throttled"
 * from "this failed". These run the real `on500` source, compiled the way the build compiles the
 * generated file, over the shape NSwag actually throws, not a hand-built `{ status }`.
 */
async function crossTheBoundary(thrown: unknown, logged: unknown[] = []): Promise<unknown> {
  try {
    flatten(
      thrown,
      errorStatus(thrown),
      error,
      parseErrorBody,
      parseIssues,
      parseCode,
      parseFieldErrors,
      parseOrigins,
      logged
    );
  } catch (crossed) {
    return crossed;
  }

  throw new Error("the catch block returned without throwing");
}

/**
 * The two messages the generated client puts on an `ApiException`: the first for a status the
 * operation declares no response type for, and the second for one it declares but whose body came
 * back empty or unparsed, as a bare `NotFound()` does. The rate limiter's 429 reads the first on an
 * operation that declares none, and is thrown as the parsed problem document on one that declares
 * `ProblemDetails`.
 */
const UNDECLARED_STATUS_MESSAGE = "An unexpected server error occurred.";
const DECLARED_STATUS_MESSAGE = "A server side error occurred.";

/**
 * NSwag's ApiException. The body arrives as unparsed text on `response`, and the message is NSwag's
 * own rather than anything the server wrote.
 */
function nswagApiException(status: number, body: string, message = UNDECLARED_STATUS_MESSAGE) {
  return Object.assign(new Error(message), {
    status,
    response: body,
    result: null,
  });
}

/**
 * An RFC-7807 body, which NSwag throws as the parsed object itself when the operation declares a
 * typed error response. `title` is the status phrase; `detail` is the sentence saying what went
 * wrong.
 */
function problemDetails(status: number, detail: string, title = "Not Found") {
  return {
    type: `https://tools.ietf.org/html/rfc9110#status.${status}`,
    title,
    status,
    detail,
  };
}

/**
 * A SvelteKit `HttpError`, which is what the refresh of an invalidated query throws from inside the
 * same `try` as the client call. Its reason lives on `body.message` and nowhere else.
 */
function refusal(status: number, message: string): unknown {
  try {
    error(status, message);
  } catch (thrown) {
    return thrown;
  }
}

const RATE_LIMIT_PROBLEM = {
  type: "https://tools.ietf.org/html/rfc6585#section-4",
  title: "Too Many Requests",
  status: 429,
  detail: "Too many requests. Please try again later.",
  code: "rate_limit_exceeded",
  error: "rate_limit_exceeded",
  error_description: "Too many requests. Please try again later.",
};
const RATE_LIMIT_BODY = JSON.stringify(RATE_LIMIT_PROBLEM);

describe("a refusal that counts the people it affects", () => {
  const body = {
    ...problemDetails(409, "Two people sign in only through this provider.", "Conflict"),
    code: "would_lock_out_users",
    affectedUserCount: 2,
  };

  it.each([
    ["parsed", body],
    ["unparsed", nswagApiException(409, JSON.stringify(body))],
  ])("carries the number when the client left the body %s", async (_, thrown) => {
    expect(errorAffectedUserCount(await crossTheBoundary(thrown))).toBe(2);
  });

  it("carries none when the body holds something else there", async () => {
    const crossed = await crossTheBoundary({ ...body, affectedUserCount: "2" });

    expect(errorAffectedUserCount(crossed)).toBeUndefined();
    expect(errorCode(crossed)).toBe("would_lock_out_users");
  });
});

describe("the status a generated remote function lets through", () => {
  it("forwards the addresses that a refused save has to approve", async () => {
    const refused = {
      ...problemDetails(400, "The connector uses an address.", "Bad Request"),
      code: "private_address_not_approved",
      origins: ["http://192.168.1.20:1337"],
    };

    for (const thrown of [refused, nswagApiException(400, JSON.stringify(refused))]) {
      const crossed = await crossTheBoundary(thrown);
      expect(errorCode(crossed)).toBe("private_address_not_approved");
      expect(errorOrigins(crossed)).toEqual(["http://192.168.1.20:1337"]);
    }
  });

  it("forwards a 429 rather than flattening it to a 500", async () => {
    const crossed = await crossTheBoundary(nswagApiException(429, RATE_LIMIT_BODY));

    expect(isHttpError(crossed)).toBe(true);
    expect(errorStatus(crossed)).toBe(429);
  });

  it("reads the status off the limiter's body from an operation that declares a ProblemDetails 429", async () => {
    const http = {
      fetch: async () =>
        new Response(RATE_LIMIT_BODY, {
          status: 429,
          headers: { "content-type": "application/problem+json" },
        }),
    };
    const thrown = await new EmailConfirmationClient("http://api.test", http).send().then(
      () => {
        throw new Error("send resolved for a 429");
      },
      (err: unknown) => err
    );

    expect(errorStatus(thrown)).toBe(429);

    const crossed = await crossTheBoundary(thrown);

    expect(isHttpError(crossed)).toBe(true);
    expect(errorStatus(crossed)).toBe(429);
    expect(errorCode(crossed)).toBe("rate_limit_exceeded");
  });

  it("keeps NSwag's boilerplate out of the message it carries", async () => {
    const crossed = await crossTheBoundary(nswagApiException(429, RATE_LIMIT_BODY));

    expect(JSON.stringify(crossed)).not.toContain("error occurred");
  });

  it("reads as throttled on the invite page, not as a dead invite", async () => {
    const crossed = await crossTheBoundary(nswagApiException(429, RATE_LIMIT_BODY));

    expect(describeSubmitError(crossed, "This invite link is invalid or has expired.")).toBe(
      rateLimitedError()
    );
  });

  it("reads as throttled where a scope refusal would name a permission", async () => {
    const crossed = await crossTheBoundary(nswagApiException(429, RATE_LIMIT_BODY));

    expect(remoteErrorMessage(crossed, "You need alerts.readwrite.")).toBe(rateLimitedError());
  });

  it("logs only an error it flattens to a 500, not a status it forwards", async () => {
    const forwarded: unknown[] = [];
    for (const status of [400, 404, 409, 410, 422, 429])
      await crossTheBoundary(problemDetails(status, "Refused"), forwarded);
    expect(forwarded).toEqual([]);

    const flattened: unknown[] = [];
    await crossTheBoundary(nswagApiException(500, ""), flattened);
    await crossTheBoundary(nswagApiException(503, ""), flattened);
    await crossTheBoundary(new TypeError("fetch failed"), flattened);
    expect(flattened).toEqual([500, 503, undefined]);
  });

  it.each([410, 422, 499])(
    "forwards a %i it does not name with its own status, not as an outage",
    async (status) => {
      const crossed = await crossTheBoundary(
        problemDetails(status, "This share link has ended.", "Gone")
      );

      expect(isHttpError(crossed) && crossed.status).toBe(status);
      expect(isApiOutage(crossed)).toBe(false);
    }
  );

  it("carries the reason and code of a 4xx it does not name", async () => {
    const crossed = await crossTheBoundary({
      ...problemDetails(410, "This share link has ended.", "Gone"),
      code: "share_link_ended",
    });

    expect(errorMessage(crossed)).toBe("This share link has ended.");
    expect(errorCode(crossed)).toBe("share_link_ended");
  });

  it("gives a 4xx it does not name a message of its own when the body carries none", async () => {
    const crossed = await crossTheBoundary({ status: 410 });

    expect(errorStatus(crossed)).toBe(410);
    expect(errorMessage(crossed)).toBe("Request failed (410)");
  });

  it.each([
    ["a 500", nswagApiException(500, "")],
    ["a 503", nswagApiException(503, "")],
    ["a 302", { status: 302 }],
    ["an unreachable API", new TypeError("fetch failed")],
  ])("flattens %s to a 500 that reads as an outage", async (_name, thrown) => {
    const crossed = await crossTheBoundary(thrown);

    expect(errorStatus(crossed)).toBe(500);
    expect(isApiOutage(crossed)).toBe(true);
  });

  it("forwards a 404 rather than flattening it to a 500", async () => {
    const crossed = await crossTheBoundary(problemDetails(404, "Data source not found: dexcom"));

    expect(isHttpError(crossed) && crossed.status).toBe(404);
  });

  it("forwards a 404 whose body is empty, as `NotFound()` sends it", async () => {
    const crossed = await crossTheBoundary(nswagApiException(404, "", DECLARED_STATUS_MESSAGE));

    expect(isHttpError(crossed) && crossed.status).toBe(404);
    expect(JSON.stringify(crossed)).not.toContain("error occurred");
  });

  it("leaves a dialog its own wording for a resource that is already gone", async () => {
    const crossed = await crossTheBoundary(nswagApiException(404, "", DECLARED_STATUS_MESSAGE));

    expect(describeSubmitError(crossed, "This data source is already gone.")).toBe(
      "This data source is already gone."
    );
  });

  it("does not read as a missing permission when an id is stale", async () => {
    const crossed = await crossTheBoundary(nswagApiException(404, "", DECLARED_STATUS_MESSAGE));

    expect(remoteErrorMessage(crossed, "Changing alerts requires alerts.readwrite.")).toBe(
      missingItemError()
    );
  });

  it("keeps a 404 detail that echoes back an id out of what it forwards", async () => {
    const crossed = await crossTheBoundary(
      problemDetails(404, "Body weight record with ID 3f2a not found")
    );

    expect(JSON.stringify(crossed)).not.toContain("3f2a");
  });

  it("says why a conflict happened rather than saying 'Conflict'", async () => {
    const crossed = await crossTheBoundary(
      problemDetails(409, "Cannot revoke an already-redeemed invite", "Conflict")
    );

    expect(isHttpError(crossed) && crossed.status).toBe(409);
    expect(describeSubmitError(crossed, "Couldn't revoke the invite.")).toBe(
      "Cannot revoke an already-redeemed invite"
    );
  });

  it.each([
    [400, "Bad Request"],
    [409, "Conflict"],
  ])("leaves the page its own sentence for a bare %i", async (status, title) => {
    const { detail: _none, ...titled } = problemDetails(status, "", title);

    for (const bare of [titled, { status }, nswagApiException(status, "")]) {
      const crossed = await crossTheBoundary(bare);

      expect(errorStatus(crossed)).toBe(status);
      expect(describeSubmitError(crossed, "The entry is not saved.")).toBe(
        "The entry is not saved."
      );
      expect(remoteErrorMessage(crossed, "The entry did not load.")).toBe(
        "The entry did not load."
      );
    }
  });

  it("names the field a validation failure came from, not the summary above it", async () => {
    const crossed = await crossTheBoundary({
      ...problemDetails(400, "One or more validation errors occurred.", "Bad Request"),
      errors: { ids: ["The ids field is required."] },
    });

    expect(describeSubmitError(crossed, "Couldn't save your changes.")).toBe(
      "The ids field is required."
    );
  });

  it("forwards the message when an invalidated query's refresh is what failed", async () => {
    const crossed = await crossTheBoundary(refusal(409, "Another device changed this entry."));

    expect(describeSubmitError(crossed, "Couldn't save your changes.")).toBe(
      "Another device changed this entry."
    );
  });

  it("recovers the reason from a body NSwag left unparsed", async () => {
    // The reason exists only as raw text on `response`; see `#lib/api/error-body.js`.
    const crossed = await crossTheBoundary(
      nswagApiException(409, JSON.stringify(problemDetails(409, "Already redeemed.", "Conflict")))
    );

    expect(errorStatus(crossed)).toBe(409);
    expect(describeSubmitError(crossed, "Couldn't save your changes.")).toBe("Already redeemed.");
  });

  it("recovers the validation map from a body NSwag left unparsed", async () => {
    const crossed = await crossTheBoundary(
      nswagApiException(
        400,
        JSON.stringify({ errors: { Label: ["The Label field is required."] } })
      )
    );

    expect(describeSubmitError(crossed, "Couldn't save your changes.")).toBe(
      "The Label field is required."
    );
  });

  it("leaves NSwag's boilerplate in place when the unparsed body is not JSON", async () => {
    const crossed = await crossTheBoundary(
      nswagApiException(503, "<html>503 Service Unavailable</html>")
    );

    expect(errorStatus(crossed)).toBe(500);
  });

  it("still flattens a status it does not forward", async () => {
    const crossed = await crossTheBoundary(nswagApiException(503, "unavailable"));

    expect(errorStatus(crossed)).toBe(500);
    expect(describeSubmitError(crossed, "Couldn't load the invite.")).toBe(
      "Couldn't load the invite."
    );
  });
});

describe("the problem code a generated remote function forwards", () => {
  it.each([400, 404, 409, 429])("carries a well-formed code on a %i", async (status) => {
    const crossed = await crossTheBoundary({
      ...problemDetails(status, "Some server text"),
      code: "role_name_taken",
    });

    expect(errorStatus(crossed)).toBe(status);
    expect(errorCode(crossed)).toBe("role_name_taken");
  });

  it("recovers the code from a body NSwag left unparsed", async () => {
    const crossed = await crossTheBoundary(
      nswagApiException(
        409,
        JSON.stringify({ ...problemDetails(409, "Taken.", "Conflict"), code: "role_name_taken" })
      )
    );

    expect(errorCode(crossed)).toBe("role_name_taken");
  });

  it.each(["Role Name Taken", "role-name-taken", "", 7, null, ["role_name_taken"]])(
    "drops a malformed code (%j)",
    async (code) => {
      const crossed = await crossTheBoundary({
        ...problemDetails(409, "Taken.", "Conflict"),
        code,
      });

      expect(errorStatus(crossed)).toBe(409);
      expect(errorCode(crossed)).toBeUndefined();
    }
  );

  it("sends no code when the body has none", async () => {
    const crossed = await crossTheBoundary(problemDetails(409, "Taken.", "Conflict"));

    expect(errorCode(crossed)).toBeUndefined();
  });

  it("keeps the fixed message on a 404 that carries a detail and a code", async () => {
    const crossed = await crossTheBoundary({
      ...problemDetails(404, "Data source not found: dexcom"),
      code: "unknown_target",
    });

    expect(errorMessage(crossed)).toBe("Not found");
    expect(errorCode(crossed)).toBe("unknown_target");
  });

  it("keeps the fixed message on a 429 that carries a detail and a code", async () => {
    const crossed = await crossTheBoundary({
      ...problemDetails(429, "GitHub said slow down", "Too Many Requests"),
      code: "github_rate_limited",
    });

    expect(errorMessage(crossed)).toBe("Too many requests");
    expect(errorCode(crossed)).toBe("github_rate_limited");
  });

  it("forwards the messages of each refused field on a 400, beside the flattened message", async () => {
    const crossed = await crossTheBoundary({
      status: 400,
      title: "One or more validation errors occurred.",
      errors: {
        value: ["Send a value of Time in range from 0 to 100."],
        days: ["Send the last N days.", 7],
        bad: 3,
      },
    });

    expect(errorStatus(crossed)).toBe(400);
    expect(errorFields(crossed)).toEqual({
      value: ["Send a value of Time in range from 0 to 100."],
      days: ["Send the last N days."],
    });
    expect(errorMessage(crossed)).toContain("Send a value of Time in range from 0 to 100.");
  });

  it("forwards the refused fields of a body NSwag left unparsed, and none where the body has none", async () => {
    const unparsed = await crossTheBoundary({
      status: 400,
      message: UNDECLARED_STATUS_MESSAGE,
      response: JSON.stringify({ errors: { field: ["CV is a value as it is now."] } }),
    });
    const coded = await crossTheBoundary({
      status: 409,
      detail: "This fact already has a goal in force.",
      code: "goal_active_for_fact",
    });

    expect(errorFields(unparsed)).toEqual({ field: ["CV is a value as it is now."] });
    expect(errorFields(coded)).toBeUndefined();
    expect(errorFields(new Error("offline"))).toBeUndefined();
  });

  it("keeps the issues beside the code on a 400", async () => {
    const issues = [
      { scope: "condition", path: "root", reason: "list_empty", field: "conditions" },
    ];
    const crossed = await crossTheBoundary({
      ...problemDetails(400, "Invalid.", "Bad Request"),
      issues,
      code: "invalid_conditions",
    });

    expect(errorIssues(crossed)).toEqual(issues);
    expect(errorCode(crossed)).toBe("invalid_conditions");
  });
});

type OperationKind = "query" | "command" | "form";
type UnauthorizedArm = (getRequestEvent: () => { locals: object }, err: typeof error) => never;

const compile401 = (kind: OperationKind) =>
  compileArm<UnauthorizedArm>("getRequestEvent, error", config.errorHandling.on401(kind));
const unauthorizedArms: Record<OperationKind, UnauthorizedArm> = {
  query: await compile401("query"),
  command: await compile401("command"),
  form: await compile401("form"),
};

/**
 * What a generated function's 401 arm does, run the way the build compiles it, with the locals the
 * hooks leave on a signed-out request to the given host, from a browser whose guest link has ended
 * or not.
 */
async function answerTo401(
  kind: OperationKind,
  isShareHost: boolean,
  guestLinkExpired = false
): Promise<unknown> {
  try {
    unauthorizedArms[kind](
      () => ({
        locals: signInLocals(isShareHost, "/people/wall", guestLinkExpired),
      }),
      error
    );
  } catch (thrown) {
    return thrown;
  }

  throw new Error("the 401 arm returned without throwing");
}

describe("a generated function refused as unauthenticated", () => {
  it("sends a query's expired session to sign in, returning to the page", async () => {
    expect(await answerTo401("query", false)).toMatchObject({
      status: 302,
      location: "/auth/login?returnUrl=%2Fpeople%2Fwall",
    });
  });

  it("fails a query on a share host rather than sending the viewer to sign in", async () => {
    const thrown = await answerTo401("query", true);

    expect(isHttpError(thrown) && thrown.status).toBe(401);
    expect(thrown).not.toHaveProperty("location");
  });

  it.each(["command", "form"] as const)(
    "fails a %s with a plain 401 for the browser to send the person to sign in",
    async (kind) => {
      const thrown = await answerTo401(kind, false);

      expect(isHttpError(thrown) && thrown.status).toBe(401);
      expect(thrown).not.toHaveProperty("location");
    }
  );

  it.each(["query", "command", "form"] as const)(
    "tells a browser whose guest link has ended that it expired, from a %s",
    async (kind) => {
      const thrown = await answerTo401(kind, false, true);

      expect(thrown).toMatchObject({
        status: 401,
        body: { code: "guest_link_expired" },
      });
      expect(thrown).not.toHaveProperty("location");
    }
  );
});

/** The settings page calls this with no fallback of its own, so the default is what ships. */
const describeAsThePageDoes = (err: unknown) => describeTotpSetupError(err);

async function wordingFor(detail: string): Promise<string> {
  return describeAsThePageDoes(await crossTheBoundary(problemDetails(400, detail, "Bad Request")));
}

describe("a refused authenticator setup", () => {
  it("turns each failure the server can raise into its own wording", async () => {
    const wordings = await Promise.all(Object.values(TotpSetupFailure).map(wordingFor));

    expect(wordings).not.toContain(totpSetupFallback());
    expect(new Set(wordings).size).toBe(Object.values(TotpSetupFailure).length);
  });

  it("names the expiry rather than the generic refusal", async () => {
    expect(await wordingFor(TotpSetupFailure.ChallengeExpired)).toContain("took too long");
  });

  it("shows no failure value to the user", async () => {
    const wordings = await Promise.all(Object.values(TotpSetupFailure).map(wordingFor));

    for (const failure of Object.values(TotpSetupFailure)) {
      expect(wordings.join(" ")).not.toContain(failure);
    }
  });

  it("falls back rather than showing a failure this build does not know", async () => {
    expect(await wordingFor("SomethingAddedLater")).toBe(totpSetupFallback());
  });

  /**
   * `Object.prototype` answers to these; a lookup that walked the chain would hand back a function
   * where the page expects a sentence.
   */
  it.each(["toString", "constructor", "hasOwnProperty"])(
    "does not mistake %s for a failure it has copy for",
    async (inherited) => {
      expect(await wordingFor(inherited)).toBe(totpSetupFallback());
    }
  );

  it("still says something when the request failed for another reason", async () => {
    const crossed = await crossTheBoundary(nswagApiException(503, "unavailable"));

    expect(describeAsThePageDoes(crossed)).toBe(totpSetupFallback());
    expect(totpSetupFallback().trim()).not.toBe("");
  });
});

describe("an authenticator setup that was refused before it started", () => {
  it("says which primary factor to add rather than naming a server error", async () => {
    const crossed = await crossTheBoundary(
      problemDetails(400, TotpSetupFailure.NoPrimaryFactor, "Bad Request")
    );

    // What the endpoint sent before it declared a 400 response type.
    expect(describeTotpSetupStartError(crossed)).not.toContain("error occurred");
    expect(describeTotpSetupStartError(crossed)).toContain("passkey");
  });

  it("does not tell someone to check a code they were never asked for", async () => {
    const crossed = await crossTheBoundary(
      problemDetails(400, TotpSetupFailure.NoPrimaryFactor, "Bad Request")
    );

    expect(describeTotpSetupStartError(crossed)).not.toBe(totpSetupFallback());
  });

  it("falls back on its own wording, not the verify step's", async () => {
    const crossed = await crossTheBoundary(nswagApiException(503, "unavailable"));

    expect(describeTotpSetupStartError(crossed)).toBe(totpSetupStartFallback());
    expect(totpSetupStartFallback().trim()).not.toBe("");
  });
});

/**
 * The 409 the alert-rule delete sends when other rules point at the target, as NSwag throws it: the
 * parsed body itself, because the operation declares a typed schema for that status.
 */
const referencingRules: ReferencingRulesResponse = {
  referencingRuleIds: ["3f2a0000-0000-0000-0000-000000000000"],
  status: 409,
  message: "Another alert rule's condition refers to this one. Update that rule first.",
};

describe("an error body that is not RFC-7807", () => {
  it("reaches the status arm its endpoint declares", async () => {
    const crossed = await crossTheBoundary(referencingRules);

    expect(isHttpError(crossed) && crossed.status).toBe(409);
  });

  it("says which rules are in the way rather than that the delete failed", async () => {
    const crossed = await crossTheBoundary(referencingRules);

    expect(describeSubmitError(crossed, "Failed to delete the alert rule.")).toBe(
      referencingRules.message
    );
  });

  it("flattens to a 500 when it declares no status of its own", async () => {
    const { status: _status, ...withoutStatus } = referencingRules;

    const crossed = await crossTheBoundary(withoutStatus);

    expect(errorStatus(crossed)).toBe(500);
  });
});

/**
 * The issues a rejected rule save carries, as the API roots them on the ProblemDetails: beside the
 * flattened `errors` map the status arm already reads.
 */
const conditionIssues = [
  { scope: "condition", path: "root", reason: "list_empty", field: null },
  {
    scope: "condition",
    path: "root",
    reason: "minutes_not_positive",
    field: "minutes",
  },
];

/** The `body` of a crossed `HttpError`, or an empty object when it has none. */
function crossedBody(err: unknown): Record<string, unknown> {
  return isHttpError(err) && err.body && typeof err.body === "object"
    ? (err.body as unknown as Record<string, unknown>)
    : {};
}

describe("a rejected rule save that carries issues", () => {
  it("forwards them on the 400 it throws", async () => {
    const crossed = await crossTheBoundary({
      ...problemDetails(400, "The rule's conditions cannot be saved.", "Bad Request"),
      errors: { "condition:root": ["list_empty"] },
      issues: conditionIssues,
    });

    expect(isHttpError(crossed) && crossed.status).toBe(400);
    expect(crossedBody(crossed).issues).toEqual(conditionIssues);
  });

  it("leaves the message the arm already derived unchanged", async () => {
    const crossed = await crossTheBoundary({
      ...problemDetails(400, "The rule's conditions cannot be saved.", "Bad Request"),
      errors: { "condition:root": ["list_empty"] },
      issues: conditionIssues,
    });

    expect(crossedBody(crossed).message).toBe("list_empty");
  });

  it("forwards them on the 409 it throws", async () => {
    const crossed = await crossTheBoundary({
      ...problemDetails(409, "The rule's conditions cannot be saved.", "Conflict"),
      issues: conditionIssues,
    });

    expect(isHttpError(crossed) && crossed.status).toBe(409);
    expect(crossedBody(crossed).issues).toEqual(conditionIssues);
  });

  it("forwards issues recovered from a body NSwag left unparsed", async () => {
    // The issues exist only in the raw text on `response`; see `#lib/api/error-body.js`.
    const crossed = await crossTheBoundary(
      nswagApiException(
        409,
        JSON.stringify({
          ...problemDetails(409, "The rule's conditions cannot be saved.", "Conflict"),
          issues: conditionIssues,
        })
      )
    );

    expect(isHttpError(crossed) && crossed.status).toBe(409);
    expect(crossedBody(crossed).issues).toEqual(conditionIssues);
  });

  it("drops issues holding a malformed entry, keeping the derived message", async () => {
    const crossed = await crossTheBoundary({
      ...problemDetails(400, "The rule's conditions cannot be saved.", "Bad Request"),
      errors: { "condition:root": ["list_empty"] },
      issues: [{ reason: "list_empty" }, "boom"],
    });

    expect(crossedBody(crossed)).not.toHaveProperty("issues");
    expect(crossedBody(crossed).message).toBe("list_empty");
  });

  it("omits issues when the body carried none", async () => {
    const crossed = await crossTheBoundary(
      problemDetails(400, "A message the server wrote.", "Bad Request")
    );

    expect(crossedBody(crossed)).not.toHaveProperty("issues");
  });

  it("never carries issues on a status it does not forward", async () => {
    const crossed = await crossTheBoundary({
      ...problemDetails(500, "Boom", "Internal Server Error"),
      issues: conditionIssues,
    });

    expect(errorStatus(crossed)).toBe(500);
    expect(crossedBody(crossed)).not.toHaveProperty("issues");
  });
});

/**
 * The status arms read `err.status`, so a typed error body that declares no `status` of its own is
 * flattened to a 500 no matter what the response said. Only a remote operation is covered: a status
 * arm is the only thing that reads these, and an endpoint the codegen does not wrap is answered by
 * whatever calls it directly.
 *
 * This guards the DECLARED spec only. The generated client casts the raw wire body (`typeStyle:
 * "Interface"`, no DTO wrapping), so an action whose real body diverges from its declaration — an
 * anonymous `BadRequest(new { error })` under an autofilled `ProblemDetails` declaration, or an
 * undeclared status — passes here and still flattens at runtime. Keeping declarations truthful is
 * on the controller and its tests.
 */
describe("every typed error body a remote operation declares", () => {
  const SPEC_URL = new URL(import.meta.resolve("@nocturne/api-client/openapi.json"));
  const SPEC_ABSENT =
    "src/Web/packages/api-client/src/openapi.json is not present — run `dotnet build src/API/Nocturne.API/Nocturne.API.csproj -p:GenerateNSwagClient=true` first.";

  type Spec = {
    paths: Record<string, Record<string, RemoteOperation>>;
    components: {
      schemas: Record<string, { properties?: Record<string, unknown> }>;
    };
  };

  type RemoteOperation = {
    "x-remote-type"?: string;
    requestBody?: { content?: Record<string, unknown> };
    responses?: Record<string, { content?: Record<string, { schema?: { $ref?: string } }> }>;
  };

  /** 401 and 403 have arms of their own that never read a body's status. */
  const READ_BY_A_STATUS_ARM = (code: string) =>
    /^[45]/.test(code) && code !== "401" && code !== "403";

  /** The codegen sends a form itself and puts the status of the response on what it throws. */
  const SENT_BY_FETCH = (operation: RemoteOperation) =>
    "application/x-www-form-urlencoded" in (operation.requestBody?.content ?? {});

  function declaredErrorBodies(spec: Spec): { where: string; schema: string }[] {
    const found: { where: string; schema: string }[] = [];

    for (const [path, methods] of Object.entries(spec.paths)) {
      for (const [method, operation] of Object.entries(methods)) {
        if (!operation?.["x-remote-type"] || SENT_BY_FETCH(operation)) continue;

        for (const [code, response] of Object.entries(operation.responses ?? {})) {
          if (!READ_BY_A_STATUS_ARM(code)) continue;

          const ref = response.content?.["application/json"]?.schema?.$ref;
          if (!ref) continue;

          found.push({
            where: `${code} ${method.toUpperCase()} ${path}`,
            schema: ref.split("/").pop()!,
          });
        }
      }
    }

    return found;
  }

  it("declares a status, so the status arm can forward it", (ctx) => {
    if (!existsSync(fileURLToPath(SPEC_URL))) ctx.skip(SPEC_ABSENT);
    const spec: Spec = JSON.parse(readFileSync(SPEC_URL, "utf8"));

    const bodies = declaredErrorBodies(spec);
    expect(bodies.length).toBeGreaterThan(0);

    const missing = bodies
      .filter(({ schema }) => !("status" in (spec.components.schemas[schema]?.properties ?? {})))
      .map(({ where, schema }) => `${where} -> ${schema}`);

    expect(missing).toEqual([]);
  });
});
