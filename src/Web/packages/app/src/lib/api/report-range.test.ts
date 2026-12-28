import { describe, expect, it, vi } from "vitest";

vi.mock("$app/server", () => ({ getRequestEvent: () => ({ locals: {} }) }));
vi.mock("#lib/server/patient-timezone.js", () => ({
  resolvePatientTimeZone: async () => "Europe/Berlin",
}));

const { resolveReportRange } = await import("./report-range");

describe("resolveReportRange", () => {
  it("names every day of a range, over a clock change", async () => {
    const range = await resolveReportRange({ from: "2026-03-28", to: "2026-03-30" });

    expect(range).toMatchObject({
      startDate: "2026-03-27T23:00:00.000Z",
      endDate: "2026-03-30T21:59:59.999Z",
      days: ["2026-03-28", "2026-03-29", "2026-03-30"],
    });
  });

  it("refuses a range no report could show, without walking it", async () => {
    await expect(
      resolveReportRange({ from: "0001-01-01", to: "9999-12-31" })
    ).rejects.toMatchObject({ status: 400 });
  });

  it("walks the longest range at once", async () => {
    const { days } = await resolveReportRange({
      days: Infinity,
      from: "1930-01-01",
      to: "2029-12-31",
    });

    expect(days).toHaveLength(36_525);
    expect(days.at(-1)).toBe("2029-12-31");
  });
});
