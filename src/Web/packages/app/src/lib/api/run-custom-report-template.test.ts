import { beforeEach, describe, expect, it, vi } from "vitest";
import { signInLocals } from "#lib/test-utils/sign-in-locals.js";

let event: Record<string, unknown>;
const run = vi.fn();

vi.mock("$app/server", async () =>
  (await import("#lib/test-utils/app-server-stub.js")).appServerStub(() => event)
);

const { runCustomReportTemplate } =
  await import("./generated/customReportTemplateRuns.generated.remote");

const ask = () => Promise.resolve(runCustomReportTemplate({ id: "agp" }));

beforeEach(() => {
  run.mockReset();
  event = {
    locals: {
      ...signInLocals(false, "/reports/agp"),
      apiClient: { customReportTemplates: { runCustomReportTemplate: run } },
    },
  };
});

describe("running a report template", () => {
  it("sends an expired session to sign in, returning to the page", async () => {
    run.mockRejectedValue({ status: 401 });

    await expect(ask()).rejects.toMatchObject({
      status: 302,
      location: "/auth/login?returnUrl=%2Freports%2Fagp",
    });
  });

  it("fails on a share host rather than sending the viewer to sign in", async () => {
    event = {
      locals: {
        ...signInLocals(true, "/reports/agp"),
        apiClient: { customReportTemplates: { runCustomReportTemplate: run } },
      },
    };
    run.mockRejectedValue({ status: 401 });

    const rejection = await ask().catch((thrown: unknown) => thrown);

    expect(rejection).toMatchObject({ status: 401 });
    expect(rejection).not.toHaveProperty("location");
  });

  it("answers any other failure with 500, and logs it", async () => {
    const log = vi.spyOn(console, "error").mockImplementation(() => {});
    run.mockRejectedValue(new Error("socket closed"));

    await expect(ask()).rejects.toMatchObject({ status: 500 });
    expect(log).toHaveBeenCalled();
  });
});
