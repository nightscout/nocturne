import { describe, it, expect, vi } from "vitest";

vi.mock("$app/state", () => import("#lib/test-stubs/app-state.js"));

import { page } from "#lib/test-stubs/app-state.js";
import { isHandedOffSession } from "./handed-off-session";

describe("isHandedOffSession", () => {
  it("is true only when the page data says the session is handed off", () => {
    page.data = { isHandedOffSession: true };
    expect(isHandedOffSession()).toBe(true);
  });

  it.each([
    ["false", { isHandedOffSession: false }],
    ["missing", {}],
    ["not a boolean", { isHandedOffSession: "true" }],
  ])("is false when the flag is %s", (_label, data) => {
    page.data = data;
    expect(isHandedOffSession()).toBe(false);
  });

  it("reads the page data each time, so a refreshed layout ends the gate", () => {
    page.data = { isHandedOffSession: true };
    expect(isHandedOffSession()).toBe(true);

    page.data = { isHandedOffSession: false };
    expect(isHandedOffSession()).toBe(false);
  });
});
