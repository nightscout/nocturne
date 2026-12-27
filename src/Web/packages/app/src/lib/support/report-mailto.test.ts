import { describe, expect, it } from "vitest";
import { reportMailto } from "./report-mailto.svelte";

const read = (href: string) => new URL(href);

describe("reportMailto", () => {
  it("puts the title and the report in the email", () => {
    const url = read(reportMailto("help@example.test", "Chart & log", "Line 1\nLine 2 #3"));

    expect(url.pathname).toBe("help@example.test");
    expect(url.searchParams.get("subject")).toBe("Chart & log");
    expect(url.searchParams.get("body")).toBe("Line 1\r\nLine 2 #3");
  });

  it("asks for a paste instead of cutting a report that is too long for a link", () => {
    const href = reportMailto("help@example.test", "é".repeat(256), "é".repeat(3000));

    expect(href.length).toBeLessThanOrEqual(2000);
    expect(read(href).searchParams.get("body")).toBe("Paste the copied report here.");
  });

  it("does not let the address add fields to the email", () => {
    const url = read(reportMailto("help@example.test?bcc=other@example.test", "Title", "Report"));

    expect(url.searchParams.has("bcc")).toBe(false);
  });
});
