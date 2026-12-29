import { describe, it, expect } from "vitest";
import { parseCode, parseErrorBody, parseOrigins, parseScopes } from "./error-body";

/**
 * An `ApiException` as NSwag throws it for a status the operation declares no
 * `ProducesResponseType` for: its own boilerplate on `message`, the server's actual body left as
 * raw text on `response`.
 */
function apiException(response: string, status = 403) {
  return {
    message: "A server side error occurred.",
    status,
    response,
    headers: {},
    result: null,
  };
}

describe("parseErrorBody", () => {
  it("recovers the detail of a curated refusal on an undeclared status", () => {
    const body = parseErrorBody(
      apiException(
        JSON.stringify({
          type: "https://tools.ietf.org/html/rfc9110#section-15.5.4",
          title: "Forbidden",
          status: 403,
          detail: "This share does not include treatment data.",
        })
      )
    );

    expect(body?.detail).toBe("This share does not include treatment data.");
    expect(body?.title).toBe("Forbidden");
  });

  it("recovers an OAuth endpoint's error_description as the detail", () => {
    const body = parseErrorBody(
      apiException(
        JSON.stringify({
          error: "invalid_grant",
          error_description: "Device code is invalid, expired, or already processed.",
        }),
        400
      )
    );

    expect(body?.detail).toBe("Device code is invalid, expired, or already processed.");
  });

  it("prefers an RFC 7807 detail to an error_description beside it", () => {
    const body = parseErrorBody(
      apiException(
        JSON.stringify({
          detail: "This share does not include treatment data.",
          error_description: "access_denied",
        })
      )
    );

    expect(body?.detail).toBe("This share does not include treatment data.");
  });

  it("recovers the validation map of an undeclared 400", () => {
    const body = parseErrorBody(
      apiException(JSON.stringify({ errors: { Label: ["The Label field is required."] } }), 400)
    );

    expect(body?.errors).toEqual({ Label: ["The Label field is required."] });
  });

  it("recovers the structured issues beside the validation map", () => {
    const issues = [{ scope: "condition", path: "root", reason: "list_empty", field: null }];
    const body = parseErrorBody(apiException(JSON.stringify({ detail: "Rejected.", issues }), 400));

    expect(body?.issues).toEqual(issues);
  });

  it("drops an issues entry that is not a validation issue", () => {
    const body = parseErrorBody(
      apiException(JSON.stringify({ issues: [{ reason: "list_empty" }, "boom"] }), 400)
    );

    expect(body?.issues).toBeUndefined();
  });

  it("drops issues the far end sent as the wrong type", () => {
    const body = parseErrorBody(apiException(JSON.stringify({ issues: "list_empty" }), 400));

    expect(body?.issues).toBeUndefined();
  });

  it("answers undefined for a body that is not JSON", () => {
    expect(parseErrorBody(apiException("<html>502 Bad Gateway</html>"))).toBeUndefined();
  });

  it("answers undefined for an empty body", () => {
    expect(parseErrorBody(apiException(""))).toBeUndefined();
    expect(parseErrorBody(apiException("   "))).toBeUndefined();
  });

  it("answers undefined for JSON that is not an object", () => {
    expect(parseErrorBody(apiException('"just a string"'))).toBeUndefined();
    expect(parseErrorBody(apiException("[1, 2, 3]"))).toBeUndefined();
    expect(parseErrorBody(apiException("null"))).toBeUndefined();
  });

  it("keeps a field the far end sent as the wrong type", () => {
    // `Object.entries("boom")` is four entries, which would reach someone as
    // their validation failure.
    const body = parseErrorBody(
      apiException(JSON.stringify({ detail: 42, title: "", errors: "boom" }))
    );

    expect(body?.detail).toBeUndefined();
    expect(body?.title).toBeUndefined();
    expect(body?.errors).toBeUndefined();
  });

  it("answers undefined for a thrown value carrying no response at all", () => {
    // A status the operation declares is thrown as the parsed body itself, which
    // has nothing left to recover.
    expect(parseErrorBody({ status: 409, detail: "Already redeemed." })).toBeUndefined();
    expect(parseErrorBody(new Error("network down"))).toBeUndefined();
    expect(parseErrorBody(undefined)).toBeUndefined();
    expect(parseErrorBody(null)).toBeUndefined();
  });
});

describe("parseScopes", () => {
  it("keeps a list of names, also off an unparsed body", () => {
    expect(parseScopes(["devices.read", "*"])).toEqual(["devices.read", "*"]);
    expect(
      parseErrorBody(apiException(JSON.stringify({ scopes: ["devices.read"] }), 403))?.scopes
    ).toEqual(["devices.read"]);
  });

  it.each(["devices.read", [], [3], null, undefined, {}])("drops %j", (value) => {
    expect(parseScopes(value)).toBeUndefined();
  });
});

describe("parseOrigins", () => {
  it("keeps a list of addresses, also off an unparsed body", () => {
    const origins = ["http://192.168.1.20:1337"];
    expect(parseOrigins(origins)).toEqual(origins);
    expect(parseErrorBody(apiException(JSON.stringify({ origins }), 400))?.origins).toEqual(
      origins
    );
  });

  it.each(["http://192.168.1.20", [], [3], undefined])("drops %j", (value) => {
    expect(parseOrigins(value)).toBeUndefined();
  });
});

describe("parseCode", () => {
  it("keeps a lower snake_case code", () => {
    expect(parseCode("role_name_taken")).toBe("role_name_taken");
    expect(parseCode("http_429")).toBe("http_429");
  });

  it.each([
    "",
    "Role_Name",
    "role-name",
    "role name",
    "role_name" + String.fromCharCode(10),
    3,
    null,
    undefined,
    {},
  ])("drops %j", (value) => {
    expect(parseCode(value)).toBeUndefined();
  });

  it("reads the code off an unparsed body and drops a malformed one", () => {
    expect(parseErrorBody(apiException(JSON.stringify({ code: "not_linked" }), 404))?.code).toBe(
      "not_linked"
    );
    expect(
      parseErrorBody(apiException(JSON.stringify({ code: "Not Linked" }), 404))?.code
    ).toBeUndefined();
  });
});
