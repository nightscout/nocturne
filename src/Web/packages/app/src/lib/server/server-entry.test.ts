import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";

const source = readFileSync(
  new URL("../../../server.js", import.meta.url),
  "utf8"
);

describe("the production entry point server.js", () => {
  it("leaves stopping to the one stop: no signal handler and no exit of its own", () => {
    expect(source).not.toMatch(/process\s*\.\s*(on|once|addListener)\s*\(/);
    expect(source).not.toMatch(/\bSIG(TERM|INT)\b/);
    expect(source).not.toMatch(/process\s*\.\s*exit\s*\(/);
  });

  it("hands its server close to the one stop", () => {
    expect(source).toMatch(
      /import\s*\{\s*setServerClose\s*\}\s*from\s*["']\.\/build\/server\/instrumentation\.server\.js["']/
    );
    expect(source).toMatch(/setServerClose\(/);
  });
});
