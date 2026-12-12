import { describe, expect, it, vi } from "vitest";
import { isHttpError, isRedirect } from "@sveltejs/kit";
import { signInLocals } from "#lib/test-utils/sign-in-locals.js";

const createIssue = vi.fn();

vi.mock("$app/server", () => ({
  getRequestEvent: () => ({
    locals: {
      ...signInLocals(false, "/support"),
      apiClient: { support: { createIssue } },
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

async function submit(): Promise<unknown> {
  try {
    return await (submitIssue as unknown as Handler)(issue);
  } catch (thrown) {
    return thrown;
  }
}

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
