import { describe, expect, it } from "vitest";
import type { EntryRecord } from "#lib/constants/entry-categories.js";
import { toCreateEntryInput, toUpdateEntryInput } from "./entry-request";

const injection = (units?: number): EntryRecord => ({
  kind: "basalInjection",
  data: { id: "injection-1", mills: 1_797_000_000_000, units },
});

describe("a long-acting injection", () => {
  it("is sent with its units", () => {
    expect(toCreateEntryInput(injection(18)).data).toMatchObject({ units: 18 });
    expect(toUpdateEntryInput(injection(18)).data).toMatchObject({ units: 18 });
  });

  it("is not sent without units", () => {
    expect(() => toCreateEntryInput(injection())).toThrow();
    expect(() => toUpdateEntryInput(injection())).toThrow();
  });
});
