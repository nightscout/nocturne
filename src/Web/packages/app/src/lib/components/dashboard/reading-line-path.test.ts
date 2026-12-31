import { describe, expect, it } from "vitest";
import { readingLinePath } from "./reading-line-path";

const field = { left: 600, right: 900 };
const numbers = (path: string) => (path.match(/-?[\d.]+/g) ?? []).map(Number);

describe("readingLinePath", () => {
  it("goes straight down to a reading under the field", () => {
    const path = readingLinePath({ x: 750, y: 300 }, field)!;
    expect(path.line).toBe("M750 34V300");
    expect(path.whole).toBe("M750 0V300");
    expect(path.dripEnd).toBe(34);
  });

  it.each([600, 604, 896, 900])("keeps the drip inside the field for a reading at %d", (x) => {
    const { drip } = readingLinePath({ x, y: 300 }, field)!;
    const start = numbers(drip)[0]!;
    const end = Number(/H(\S+)V0/.exec(drip)![1]);
    // Half the width of the stroke can stand past an edge.
    expect(start).toBeGreaterThanOrEqual(598.75);
    expect(end).toBeLessThanOrEqual(901.25);
  });

  it.each([
    [200, "M600 1.25H214Q200 1.25 200 15.25V300"],
    [1000, "M900 1.25H986Q1000 1.25 1000 15.25V300"],
  ])("runs along the seam to a reading beside the field, at %d", (x, line) => {
    expect(readingLinePath({ x, y: 300 }, field)!.line).toBe(line);
  });

  it("turns in the room there is for a reading just beside the field", () => {
    expect(readingLinePath({ x: 595, y: 300 }, field)!.line).toBe(
      "M600 1.25H600Q595 1.25 595 6.25V300"
    );
  });

  it("has no line to a reading on the seam", () => {
    expect(readingLinePath({ x: 750, y: 1 }, field)).toBeNull();
  });
});
