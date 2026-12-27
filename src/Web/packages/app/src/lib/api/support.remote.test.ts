import { beforeEach, describe, expect, it, vi } from "vitest";
import { isHttpError, isRedirect } from "@sveltejs/kit";
import { signInLocals } from "#lib/test-utils/sign-in-locals.js";

const createIssue = vi.fn();
const getSupportConfig = vi.fn();
const fetchStub = vi.fn();
vi.stubGlobal("fetch", fetchStub);

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: {
      ...signInLocals(false, "/support"),
      apiClient: { support: { createIssue, getSupportConfig } },
    },
  }),
  form: (_schema: unknown, fn: unknown) => fn,
}));

vi.mock("#lib/api/generated/supports.generated.remote.js", () => ({}));

const { submitIssue } = await import("./support.remote");

type Handler = (data: Record<string, unknown>) => Promise<unknown>;

const issue = {
  template: "bug",
  title: "Chart is blank",
  description: "The chart shows no readings.",
  diagnosticInfo: "{}",
};

async function submit(fields: Record<string, unknown> = {}): Promise<unknown> {
  try {
    return await (submitIssue as unknown as Handler)({ ...issue, ...fields });
  } catch (thrown) {
    return thrown;
  }
}

beforeEach(() => {
  createIssue.mockReset();
  getSupportConfig.mockReset();
  fetchStub.mockReset();
});

describe("submitIssue", () => {
  it("fails an issue the API refuses with 401 with a plain 401, for the browser to send the person to sign in", async () => {
    createIssue.mockRejectedValue({ status: 401 });

    const thrown = await submit();

    expect(isHttpError(thrown) && thrown.status).toBe(401);
    expect(isRedirect(thrown)).toBe(false);
  });

  it("reports another refusal as its own failure", async () => {
    createIssue.mockRejectedValue({ status: 403 });

    const thrown = await submit();

    expect(isHttpError(thrown) && thrown.status).toBe(403);
  });
});

describe("who sent the issue", () => {
  const accountBilling = { mode: "api", url: "https://operator.example/support" };

  /** The two arguments after the images: the typed address, and whether the form gave its notice. */
  const reporterArguments = () => createIssue.mock.calls[0].slice(10);

  it("passes the typed address and the notice of the form to the API", async () => {
    createIssue.mockResolvedValue({ issueNumber: 1 });

    await submit({ contactEmail: "ada@example.test", shareReporter: "true" });

    expect(reporterArguments()).toEqual(["ada@example.test", true]);
  });

  it("asks the API to name nobody when the form gave no notice", async () => {
    createIssue.mockResolvedValue({ issueNumber: 1 });

    await submit();

    expect(reporterArguments()).toEqual([undefined, false]);
  });

  it("sends an account report through the API when the server shares the reporter", async () => {
    getSupportConfig.mockResolvedValue({ accountBilling, reporterShared: true });
    createIssue.mockResolvedValue({ issueNumber: 1 });

    await submit({ channel: "operator", template: "account", shareReporter: "true" });

    expect(createIssue).toHaveBeenCalledOnce();
    expect(createIssue.mock.calls[0][0]).toBe("account");
    expect(reporterArguments()).toEqual([undefined, true]);
    expect(fetchStub).not.toHaveBeenCalled();
  });

  it("sends an account report straight to the operator, naming nobody, when it does not", async () => {
    getSupportConfig.mockResolvedValue({ accountBilling, reporterShared: false });
    fetchStub.mockResolvedValue(new Response("{}", { status: 201 }));

    await submit({
      channel: "operator",
      template: "account",
      contactEmail: "ada@example.test",
      shareReporter: "true",
    });

    expect(createIssue).not.toHaveBeenCalled();
    expect(fetchStub.mock.calls[0][0]).toBe(accountBilling.url);
    const sent = fetchStub.mock.calls[0][1].body as FormData;
    expect(sent.has("contactEmail")).toBe(false);
    expect(sent.has("shareReporter")).toBe(false);
  });
});
