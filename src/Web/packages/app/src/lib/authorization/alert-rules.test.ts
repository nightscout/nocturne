import { describe, expect, it } from "vitest";
import { canChangeAlertRules } from "./alert-rules";

describe("canChangeAlertRules", () => {
  it("allows a member holding alerts.readwrite, and full access", () => {
    expect(canChangeAlertRules(["glucose.read", "alerts.readwrite"])).toBe(true);
    expect(canChangeAlertRules(["*"])).toBe(true);
  });

  it("refuses a member who can only read or acknowledge alerts", () => {
    expect(canChangeAlertRules(["alerts.read", "alerts.acknowledge"])).toBe(false);
  });

  it("refuses when nothing was resolved", () => {
    expect(canChangeAlertRules(undefined)).toBe(false);
  });
});
