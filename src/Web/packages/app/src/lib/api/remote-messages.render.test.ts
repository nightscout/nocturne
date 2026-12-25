import { afterAll, beforeAll, describe, expect, it, vi } from "vitest";
import { runWithLocale } from "wuchale/load-utils/server";
import { NotificationLabel } from "@nocturne/api-client";
import { seedCatalogue } from "#lib/test-stubs/catalogue-seed.js";
import { resolveNotificationLabel } from "#lib/utils/notification-labels.svelte.js";

vi.mock("$app/server", () => ({ getRequestEvent: () => ({ locals: {} }) }));
vi.mock("#lib/server/patient-timezone.js", () => ({ resolvePatientTimeZone: async () => null }));

const { resolveReportRange } = await import("./report-range.js");

let restore: () => void;

beforeAll(async () => {
  restore = await seedCatalogue([
    {
      text: "The date range is too long. Select a shorter range.",
      de: "Der Zeitraum ist zu lang.",
    },
    { text: "An alert channel stopped", de: "Ein Alarmkanal ist ausgefallen" },
  ]);
}, 120_000);

afterAll(() => restore());

const refusalIn = (language: "en" | "de") =>
  runWithLocale(language, () =>
    resolveReportRange({ from: "1900-01-01", to: "2026-01-01" }).catch(
      (err: { body: { message: string } }) => err.body.message
    )
  );

describe("sentences outside components, under the production translation transform", () => {
  it("answers a refused request in the language of its reader", async () => {
    await expect(refusalIn("de")).resolves.toBe("Der Zeitraum ist zu lang.");
    await expect(refusalIn("en")).resolves.toBe(
      "The date range is too long. Select a shorter range."
    );
  });

  it("words a notification in the language of its reader", async () => {
    await expect(
      runWithLocale("de", () => resolveNotificationLabel(NotificationLabel.AlertChannelStopped))
    ).resolves.toBe("Ein Alarmkanal ist ausgefallen");
  });
});
