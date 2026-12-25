import { describe, it, expect, vi } from "vitest";
import { isValidationError } from "@sveltejs/kit";

let answer: () => Response;
const lookup = vi.fn();

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: { apiClient: { baseUrl: "http://api.test", oAuth: { getDeviceInfo: lookup } } },
    request: { headers: { get: () => null } },
    fetch: () => Promise.resolve(answer()),
  }),
  query: (_schema: unknown, fn: unknown) => fn,
  command: (_schema: unknown, fn: unknown) => fn,
  form: (_schema: unknown, fn: unknown) => fn,
}));

vi.spyOn(console, "error").mockImplementation(() => {});

const { approveDeviceForm, denyDeviceForm, getDeviceInfo, lookupDeviceForm } =
  await import("./oauth.remote");

type Handler = (
  data: { user_code: string },
  issue: { user_code: (message: string) => { message: string } }
) => Promise<unknown>;

const issue = { user_code: (message: string) => ({ message }) };

const FALLBACK = "This device code is not valid, or it expired. Check the code and try again.";

/** The sentence the device page shows beside the code field. */
async function shownFor(handler: unknown, response?: Response | Error): Promise<string> {
  answer = () => {
    if (response instanceof Response) return response;
    throw response;
  };

  try {
    await (handler as Handler)({ user_code: "ABCD-EFGH" }, issue);
  } catch (thrown) {
    // SvelteKit types the guard as `ActionFailure`, but `invalid` throws a
    // `ValidationError` carrying the issues it was handed.
    if (isValidationError(thrown)) {
      const { issues } = thrown as unknown as { issues: { message: string }[] };
      return issues[0].message;
    }
    throw thrown;
  }

  throw new Error("the form resolved where it was expected to reject");
}

const oauthRefusal = (errorDescription?: string) =>
  new Response(
    JSON.stringify({
      error: "invalid_grant",
      ...(errorDescription && { error_description: errorDescription }),
    }),
    { status: 400 }
  );

describe.each([
  ["approving", approveDeviceForm],
  ["denying", denyDeviceForm],
])("%s a device code the API refuses", (_, handler) => {
  it("shows the API's own sentence", async () => {
    const shown = await shownFor(
      handler,
      oauthRefusal("Device code is invalid, expired, or already processed.")
    );

    expect(shown).toBe("Device code is invalid, expired, or already processed.");
  });

  it("keeps its own sentence when the API gave none", async () => {
    expect(await shownFor(handler, oauthRefusal())).toBe(FALLBACK);
    expect(await shownFor(handler, new Response("", { status: 400 }))).toBe(FALLBACK);
  });

  it.each([
    ["the API is down", () => new Response("", { status: 503 })],
    ["the network drops", () => new TypeError("fetch failed")],
  ])("says that the answer was not saved when %s", async (_name, failure) => {
    expect(await shownFor(handler, failure())).toBe(
      "Nocturne could not save your answer. Wait a minute and try again."
    );
  });

  it("names the wait when the rate limiter turns it away", async () => {
    expect(await shownFor(handler, new Response("", { status: 429 }))).toBe(
      "Too many attempts. Wait a minute and try again."
    );
  });
});

describe("looking up a device code", () => {
  const refusal = { status: 404, message: "Not found" };
  /** The generated client throws the body of a declared error as it is, with no status. */
  const declaredRefusal = {
    error: "expired_token",
    error_description: "Device code has expired. Please request a new one.",
  };

  it.each([
    ["an outage", { status: 503 }, 503],
    ["a network failure", new TypeError("fetch failed"), 503],
    ["a rate limit", { status: 429 }, 429],
    ["a refused code", refusal, 400],
    ["a refused code whose body has no status", declaredRefusal, 400],
  ])("answers %s with a status of its own", async (_name, failure, status) => {
    lookup.mockRejectedValue(failure);

    await expect(
      (getDeviceInfo as unknown as (arg: { userCode: string }) => Promise<unknown>)({
        userCode: "ABCD-EFGH",
      })
    ).rejects.toMatchObject({ status });
  });

  it.each([
    [{ status: 503 }, "Nocturne could not check the code. Wait a minute and try again."],
    [
      new TypeError("fetch failed"),
      "Nocturne could not check the code. Wait a minute and try again.",
    ],
    [refusal, FALLBACK],
    [declaredRefusal, FALLBACK],
  ])("shows on the form what a failure means", async (failure, copy) => {
    lookup.mockRejectedValue(failure);

    expect(await shownFor(lookupDeviceForm)).toBe(copy);
  });
});
