import { render } from "vitest-browser-svelte";
import { page as browser } from "vitest/browser";
import { describe, it, expect, beforeEach, vi } from "vitest";
import { page } from "$app/state";
import { fakeRemoteQuery } from "#lib/api/fake-remote-query.svelte.js";
import type { MyFitnessPalMatchingSettings } from "@nocturne/api-client";

const server = vi.hoisted(() => ({
  query: undefined as unknown as () => unknown,
  reads: 0,
  saved: [] as unknown[],
  scopes: ["tenant.settings"] as string[],
}));

vi.mock("#lib/api/generated/myFitnessPalSettings.generated.remote.js", () => ({
  getMyFitnessPalSettings: () => {
    server.reads++;
    return server.query();
  },
  saveMyFitnessPalSettings: async (settings: unknown) => {
    server.saved.push(settings);
    return settings;
  },
}));
vi.mock("#lib/api/generated/myPermissions.generated.remote.js", () => ({
  getMyPermissions: () => ({
    current: { scopes: server.scopes, refusedAsDemoSubject: false },
  }),
}));
vi.mock("#lib/components/connectors/ConnectorSetup.svelte", async () => ({
  default: (await import("#lib/test-stubs/ConnectorSetup.test-stub.svelte"))
    .default,
}));
vi.mock("./RepullHistoryCard.svelte", () => ({ default: () => {} }));
vi.mock("svelte-sonner", () => ({
  toast: { success: vi.fn(), error: vi.fn() },
}));

import ConnectorPage from "./+page.svelte";

const stored: MyFitnessPalMatchingSettings = {
  matchTimeWindowMinutes: 45,
  matchCarbTolerancePercent: 15,
  matchCarbToleranceGrams: 7,
  enableMatchNotifications: true,
};

function openPage(
  connector: string,
  read: () => Promise<unknown> = async () => stored
) {
  page.params = { connector };
  server.query = fakeRemoteQuery(read) as never;
  return render(ConnectorPage);
}

describe("MyFitnessPal match settings on the connector page", () => {
  beforeEach(() => {
    server.saved = [];
    server.reads = 0;
    server.scopes = ["tenant.settings"];
  });

  it("shows the switch and window the read returned", async () => {
    openPage("myfitnesspal");

    await expect
      .element(browser.getByLabelText("Tell me about a possible match"))
      .toBeChecked();
    await expect
      .element(browser.getByLabelText("Match window in minutes"))
      .toHaveValue(45);
    await expect
      .element(browser.getByLabelText("Carb tolerance in percent"))
      .toHaveValue(15);
    await expect
      .element(browser.getByLabelText("Carb tolerance in grams"))
      .toHaveValue(7);
  });

  it("saves a changed percent tolerance and leaves the rest as read", async () => {
    openPage("myfitnesspal");

    await browser.getByLabelText("Carb tolerance in percent").fill("25");
    await browser.getByTestId("myfitnesspal-matching-save").click();

    await vi.waitFor(() => expect(server.saved).toHaveLength(1));
    expect(server.saved[0]).toEqual({
      ...stored,
      matchCarbTolerancePercent: 25,
    });
  });

  it("saves a changed grams tolerance and leaves the rest as read", async () => {
    openPage("myfitnesspal");

    await browser.getByLabelText("Carb tolerance in grams").fill("12");
    await browser.getByTestId("myfitnesspal-matching-save").click();

    await vi.waitFor(() => expect(server.saved).toHaveLength(1));
    expect(server.saved[0]).toEqual({ ...stored, matchCarbToleranceGrams: 12 });
  });

  it("saves a change with the other fields as they were read", async () => {
    openPage("myfitnesspal");

    await browser.getByLabelText("Tell me about a possible match").click();
    await browser.getByLabelText("Match window in minutes").fill("60");
    await browser.getByTestId("myfitnesspal-matching-save").click();

    await vi.waitFor(() => expect(server.saved).toHaveLength(1));
    expect(server.saved[0]).toEqual({
      matchTimeWindowMinutes: 60,
      matchCarbTolerancePercent: 15,
      matchCarbToleranceGrams: 7,
      enableMatchNotifications: false,
    });
  });

  it("refuses a window outside the bounds before saving", async () => {
    openPage("myfitnesspal");

    await browser.getByLabelText("Match window in minutes").fill("0");

    await expect
      .element(browser.getByTestId("myfitnesspal-matching-save"))
      .toBeDisabled();
  });

  it.each([
    ["Carb tolerance in percent", "0", "100"],
    ["Carb tolerance in grams", "0", "1000"],
  ])("shows %s with its own range from %s to %s", async (label, min, max) => {
    openPage("myfitnesspal");

    const field = browser.getByLabelText(label);
    await expect.element(field).toHaveAttribute("min", min);
    await expect.element(field).toHaveAttribute("max", max);
  });

  it.each([
    ["Carb tolerance in percent", "101"],
    ["Carb tolerance in percent", "-1"],
    ["Carb tolerance in percent", "1.5"],
    ["Carb tolerance in grams", "1001"],
    ["Carb tolerance in grams", "-1"],
    ["Carb tolerance in grams", ""],
  ])("refuses %s of %j before saving", async (label, text) => {
    openPage("myfitnesspal");

    await browser.getByLabelText(label).fill(text);

    await expect
      .element(browser.getByTestId("myfitnesspal-matching-save"))
      .toBeDisabled();
  });

  it.each([
    ["Carb tolerance in percent", "0"],
    ["Carb tolerance in percent", "100"],
    ["Carb tolerance in grams", "0"],
    ["Carb tolerance in grams", "1000"],
  ])("accepts %s of %j at the bounds", async (label, text) => {
    openPage("myfitnesspal");

    await browser.getByLabelText(label).fill(text);

    await expect
      .element(browser.getByTestId("myfitnesspal-matching-save"))
      .toBeEnabled();
  });

  it("shows the server's message and offers no save when the read fails", async () => {
    openPage("myfitnesspal", async () => {
      throw {
        status: 503,
        message:
          "Settings could not be read and have not been changed. Try again.",
      };
    });

    await expect
      .element(browser.getByTestId("myfitnesspal-matching-read-error"))
      .toHaveTextContent(
        "Settings could not be read and have not been changed. Try again."
      );
    await expect
      .element(browser.getByTestId("myfitnesspal-matching-save"))
      .not.toBeInTheDocument();
  });

  it("tells a reader without the settings scope why, shows no card and reads nothing", async () => {
    server.scopes = ["glucose.read"];
    openPage("myfitnesspal");

    await expect
      .element(browser.getByTestId("myfitnesspal-matching-read-only"))
      .toBeVisible();
    await expect
      .element(browser.getByTestId("myfitnesspal-matching"))
      .not.toBeInTheDocument();
    expect(server.reads).toBe(0);
  });

  it("does not show the card on another connector's page", async () => {
    openPage("dexcom");

    await expect
      .element(browser.getByTestId("myfitnesspal-matching"))
      .not.toBeInTheDocument();
  });
});
