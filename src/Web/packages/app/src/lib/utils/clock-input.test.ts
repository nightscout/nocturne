import { describe, expect, it } from "vitest";
import { clockInputMills, clockInputValue } from "./clock-input";

const at = Date.parse("2026-03-14T20:15:30Z");

describe("a datetime-local value", () => {
  it("reads and names an instant on the clock of the zone given", () => {
    expect(clockInputValue(at, "Asia/Kathmandu")).toBe("2026-03-15T02:00");
    expect(clockInputValue(at, "America/Los_Angeles")).toBe("2026-03-14T13:15");
    expect(clockInputMills("2026-03-15T02:00", "Asia/Kathmandu")).toBe(
      Date.parse("2026-03-14T20:15:00Z")
    );
    expect(clockInputMills("2026-03-14T13:15", "America/Los_Angeles")).toBe(
      Date.parse("2026-03-14T20:15:00Z")
    );
  });

  it("is on the viewer's clock when no zone is given", () => {
    const local = new Date(2026, 2, 5, 7, 8).getTime();

    expect(clockInputValue(local)).toBe("2026-03-05T07:08");
    expect(clockInputMills("2026-03-05T07:08")).toBe(local);
  });

  it("names the first time after a clock change for one that the clock leaves out", () => {
    // Berlin has no 02:30 on 29 March 2026.
    expect(clockInputMills("2026-03-29T02:30", "Europe/Berlin")).toBe(
      Date.parse("2026-03-29T01:30:00Z")
    );
  });

  it.each([undefined, "Asia/Kathmandu"])("names no instant when it is cleared, in %s", (zone) => {
    expect(clockInputMills("", zone)).toBeNaN();
  });
});
