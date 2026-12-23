import { describe, it, expect, vi, beforeEach } from "vitest";
import { isRedirect, isValidationError } from "@sveltejs/kit";

let login: (body: unknown) => Promise<{ success?: boolean; recoveryCodes?: string[] | null }>;
let recoveryVerify: (body: unknown) => Promise<{ success?: boolean }>;
let isRemoteRequest = true;
const oidcLogout = vi.fn();
const deleted: string[] = [];

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    isRemoteRequest,
    cookies: { delete: (name: string) => deleted.push(name), set: () => {} },
    locals: {
      apiClient: {
        oidc: { logout: () => oidcLogout() },
        totp: { login: (body: unknown) => login(body) },
        passkey: { recoveryVerify: (body: unknown) => recoveryVerify(body) },
      },
    },
  }),
  query: (_schema: unknown, fn: unknown) => fn,
  command: (_schema: unknown, fn: unknown) => fn,
  form: (_schema: unknown, fn: unknown) => fn,
}));

vi.spyOn(console, "error").mockImplementation(() => {});

const { logoutSession, signInWithAuthenticator, signInWithRecoveryCode } =
  await import("./auth.remote");

type Submission = {
  stepUpToken: string;
  code: string;
  trustDevice?: boolean;
};

type Handler = (
  data: Submission,
  issue: { code: (message: string) => { message: string } }
) => Promise<unknown>;

const issue = { code: (message: string) => ({ message }) };

const NOT_A_MEMBER =
  "Your account is not a member here. Go back to sign in, or ask for membership.";
const RATE_LIMITED = "Too many attempts. Wait a few minutes and try again.";
const NOT_ACCEPTED =
  "The code was not accepted. Type the current code from your app. If this does not work, go back and sign in again.";

/** What the generated client throws for a response the API answered with `status`. */
const apiException = (status: number) =>
  Object.assign(new Error(`The server answered ${status}`), { status });

async function submit(data: Partial<Submission> = {}): Promise<unknown> {
  try {
    return await (signInWithAuthenticator as unknown as Handler)(
      { stepUpToken: "step-up", code: "123456", ...data },
      issue
    );
  } catch (thrown) {
    return thrown;
  }
}

/** The sentence the sign-in form shows beside the code field. */
async function shownFor(status: number): Promise<string> {
  login = () => Promise.reject(apiException(status));

  const thrown = await submit();

  if (!isValidationError(thrown)) {
    throw new Error("the form did not reject with a validation error");
  }
  const { issues } = thrown as unknown as { issues: { message: string }[] };
  return issues[0].message;
}

describe("signing in with an authenticator code", () => {
  beforeEach(() => {
    login = () => Promise.resolve({ success: true });
  });

  it("sends the step-up token, the code, the trust choice and that it shows recovery codes to the API", async () => {
    const sent: unknown[] = [];
    login = (body) => {
      sent.push(body);
      return Promise.resolve({ success: true });
    };

    await submit({ trustDevice: true });

    expect(sent).toEqual([
      { stepUpToken: "step-up", code: "123456", trustDevice: true, showsRecoveryCodes: true },
    ]);
  });

  it("tells the person a limit turned the attempt away on a 429", async () => {
    expect(await shownFor(429)).toBe(RATE_LIMITED);
  });

  it("tells the person the account is not a member on a 403", async () => {
    expect(await shownFor(403)).toBe(NOT_A_MEMBER);
  });

  it("tells the person the code was not accepted on a 400", async () => {
    expect(await shownFor(400)).toBe(NOT_ACCEPTED);
  });

  it("tells the person the code was not accepted when the API says it failed", async () => {
    login = () => Promise.resolve({ success: false });

    const thrown = await submit();

    expect(isValidationError(thrown)).toBe(true);
    const { issues } = thrown as unknown as { issues: { message: string }[] };
    expect(issues[0].message).toBe(NOT_ACCEPTED);
  });

  it("treats an empty answer as a code that was not accepted, not as a failed request", async () => {
    login = () => Promise.resolve(undefined as never);
    vi.mocked(console.error).mockClear();

    const thrown = await submit();

    expect(isValidationError(thrown)).toBe(true);
    const { issues } = thrown as unknown as { issues: { message: string }[] };
    expect(issues[0].message).toBe(NOT_ACCEPTED);
    expect(console.error).not.toHaveBeenCalled();
  });

  it("answers without redirecting once the API accepts the code, so a closed form starts no navigation", async () => {
    expect(await submit()).toEqual({ recoveryCodes: [] });
  });

  it("answers with the first recovery codes the API issued", async () => {
    login = () => Promise.resolve({ success: true, recoveryCodes: ["AAAAA-BBBBB"] });

    expect(await submit()).toEqual({ recoveryCodes: ["AAAAA-BBBBB"] });
  });
});

describe("signing in with a recovery code", () => {
  const ENROLMENT = "/auth/recovery/passkey?username=alex";

  async function submitRecovery(): Promise<unknown> {
    try {
      return await (
        signInWithRecoveryCode as unknown as (
          data: { username: string; code: string },
          issue: { code: (message: string) => { message: string } }
        ) => Promise<unknown>
      )({ username: "alex", code: "AAAA-BBBB" }, issue);
    } catch (thrown) {
      return thrown;
    }
  }

  beforeEach(() => {
    recoveryVerify = () => Promise.resolve({ success: true });
    isRemoteRequest = true;
  });

  it("answers an enhanced submit with the enrolment address instead of redirecting", async () => {
    expect(await submitRecovery()).toEqual({ enrolment: ENROLMENT });
  });

  it("redirects a plain post to the enrolment page, so it works without JavaScript", async () => {
    isRemoteRequest = false;

    const thrown = await submitRecovery();

    expect(isRedirect(thrown)).toBe(true);
    expect(thrown).toMatchObject({ status: 303, location: ENROLMENT });
  });

  it.each([
    [429, "Too many attempts. Wait a few minutes and try again."],
    [400, "This username and recovery code do not match."],
  ])("tells the person what a %i with a problem code means", async (status, shown) => {
    recoveryVerify = () => Promise.reject(Object.assign(apiException(status), { code: "refused" }));

    const thrown = await submitRecovery();

    expect(isValidationError(thrown)).toBe(true);
    const { issues } = thrown as unknown as { issues: { message: string }[] };
    expect(issues[0].message).toBe(shown);
  });

  it("neither answers nor redirects when the API refuses the code", async () => {
    recoveryVerify = () => Promise.resolve({ success: false });

    expect(isValidationError(await submitRecovery())).toBe(true);
  });
});

describe("signing out", () => {
  beforeEach(() => {
    deleted.length = 0;
    oidcLogout.mockReset().mockResolvedValue({});
  });

  it("revokes the session at the API and clears the sign-in cookies", async () => {
    await expect((logoutSession as unknown as () => Promise<unknown>)()).resolves.toEqual({
      success: true,
    });

    expect(oidcLogout).toHaveBeenCalledOnce();
    expect(deleted.length).toBeGreaterThan(0);
  });

  it("clears the sign-in cookies when the API refuses, with a problem code or not", async () => {
    oidcLogout.mockRejectedValue(Object.assign(apiException(403), { code: "refused" }));

    await expect((logoutSession as unknown as () => Promise<unknown>)()).resolves.toEqual({
      success: true,
    });

    expect(deleted.length).toBeGreaterThan(0);
  });
});
