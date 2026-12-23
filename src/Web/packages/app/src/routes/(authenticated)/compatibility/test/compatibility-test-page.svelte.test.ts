import { beforeEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { ForwardingFailure } from "#lib/api/index.js";
import { remoteQuery, remoteQueryError } from "#lib/test-stubs/remote-resource.js";

const run = vi.hoisted(() => ({
  result: {} as Record<string, unknown>,
  error: undefined as unknown,
}));

vi.mock("./data.remote", () => ({
  runCompatibilityTest: () =>
    run.error ? remoteQueryError(run.error) : remoteQuery(() => run.result),
}));

import CompatibilityTestPage from "./+page.svelte";

const answered = { nightscoutStatusCode: 200, nocturneStatusCode: 200 };

describe("the compatibility test results", () => {
  beforeEach(() => {
    run.result = {};
    run.error = undefined;
  });

  it.each([
    [ForwardingFailure.TimedOut, "Nightscout did not answer in time. Try again later."],
    [ForwardingFailure.InvalidUrl, "The Nightscout URL must start with http:// or https://."],
    [ForwardingFailure.OutsideBase, "The path must stay under the Nightscout URL."],
    [
      ForwardingFailure.CredentialRoute,
      "This path holds a Nocturne credential. Nocturne never sends it to another host.",
    ],
    [ForwardingFailure.NotConfigured, "No Nightscout URL is set. Enter the URL."],
    [
      ForwardingFailure.Failed,
      "The request to Nightscout failed. Check the Nightscout URL and try again.",
    ],
    ["NotAReason", "The request to Nightscout failed. Check the Nightscout URL and try again."],
  ])(
    "shows one fixed sentence for a Nightscout request that failed (%s)",
    async (failure, sentence) => {
      run.result = {
        nocturneStatusCode: 200,
        nightscoutFailure: failure,
        nightscoutError: "Failed to connect: mongodb://owner:hunter2@db.example/ns",
      };

      await render(CompatibilityTestPage);
      await page.getByRole("button", { name: "Run test" }).click();

      await expect.element(page.getByText(sentence)).toBeVisible();
      await expect.element(page.getByText(/hunter2/)).not.toBeInTheDocument();
    }
  );

  it.each([
    [ForwardingFailure.InvalidUrl, "The Nightscout URL must start with http:// or https://."],
    [ForwardingFailure.OutsideBase, "The path must stay under the Nightscout URL."],
    [
      ForwardingFailure.CredentialRoute,
      "This path holds a Nocturne credential. Nocturne never sends it to another host.",
    ],
  ])("shows only the failure sentence for a refused test (%s)", async (failure, sentence) => {
    run.result = {
      queryPath: "/api/v1/entries",
      method: "GET",
      nightscoutResponseTimeMs: 0,
      nocturneResponseTimeMs: 0,
      nightscoutFailure: failure,
      nocturneFailed: false,
      refused: true,
    };

    await render(CompatibilityTestPage);
    await page.getByRole("button", { name: "Run test" }).click();

    await expect.element(page.getByText(sentence, { exact: true })).toBeVisible();
    await expect.element(page.getByText("Nocturne status")).not.toBeInTheDocument();
    await expect.element(page.getByText("Nightscout status")).not.toBeInTheDocument();
    await expect.element(page.getByText("Nocturne time")).not.toBeInTheDocument();
    await expect.element(page.getByText(/Responses/)).not.toBeInTheDocument();
    await expect.element(page.getByText("Unified diff")).not.toBeInTheDocument();
    await expect.element(page.getByText("Nocturne response")).not.toBeInTheDocument();
  });

  it("shows one fixed sentence for a Nocturne request that failed", async () => {
    run.result = {
      ...answered,
      nocturneStatusCode: undefined,
      nocturneFailed: true,
      nocturneError: "Failed to connect: mongodb://owner:hunter2@db.example/ns",
    };

    await render(CompatibilityTestPage);
    await page.getByRole("button", { name: "Run test" }).click();

    await expect
      .element(page.getByText("The request to Nocturne failed. Try again."))
      .toBeVisible();
    await expect.element(page.getByText(/hunter2/)).not.toBeInTheDocument();
  });

  it.each([
    ["compatibility_url_missing", "No Nightscout URL is set. Enter the URL."],
    ["compatibility_path_missing", "Enter the path to test."],
    [undefined, "An error occurred"],
    ["not_a_known_code", "An error occurred"],
  ])("shows one fixed sentence for a refused request (%s)", async (code, sentence) => {
    run.error = {
      status: 400,
      body: {
        message: "Could not connect to mongodb://owner:hunter2@db.example/ns",
        ...(code ? { code } : {}),
      },
    };

    await render(CompatibilityTestPage);
    await page.getByRole("button", { name: "Run test" }).click();

    await expect.element(page.getByText(sentence)).toBeVisible();
    await expect.element(page.getByText(/hunter2/)).not.toBeInTheDocument();
  });
});
