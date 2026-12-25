import { describe, expect, it, vi } from "vitest";
import { checkSite } from "./api-check.js";

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });

describe("checkSite", () => {
  it("reads the version from the probe, without credentials", async () => {
    const fetchImpl = vi.fn(async () => json({ name: "Nocturne", version: "0.5.0" }));

    await expect(checkSite("example.com", fetchImpl)).resolves.toEqual({
      kind: "ok",
      version: "0.5.0",
    });
    expect(fetchImpl).toHaveBeenCalledWith(
      "https://example.com/api/v4/status/probe",
      expect.objectContaining({ mode: "cors", credentials: "omit" })
    );
  });

  it("reports an error status", async () => {
    const fetchImpl = vi.fn(async () => json({}, 429));
    await expect(checkSite("example.com", fetchImpl)).resolves.toEqual({
      kind: "status",
      status: 429,
    });
  });

  it.each([
    ["a page", new Response("<html></html>", { status: 200 })],
    ["other JSON", json({ name: "Something else" })],
  ])("tells %s from Nocturne", async (_, response) => {
    await expect(checkSite("example.com", async () => response)).resolves.toEqual({
      kind: "not-nocturne",
    });
  });

  it("reports a server that answers without CORS as blocked", async () => {
    const fetchImpl = vi.fn(async (_url: RequestInfo | URL, init?: RequestInit) => {
      if (init?.mode === "cors") throw new TypeError("Failed to fetch");
      return new Response(null);
    });

    await expect(checkSite("example.com", fetchImpl)).resolves.toEqual({ kind: "blocked" });
    expect(fetchImpl).toHaveBeenLastCalledWith(
      "https://example.com/",
      expect.objectContaining({ mode: "no-cors" })
    );
  });

  it("reports a server the browser cannot reach", async () => {
    const fetchImpl = vi.fn(async () => {
      throw new TypeError("Failed to fetch");
    });
    await expect(checkSite("example.com", fetchImpl)).resolves.toEqual({ kind: "unreachable" });
  });

  it("reports a timeout", async () => {
    const fetchImpl = vi.fn(async () => {
      throw new DOMException("The operation timed out.", "TimeoutError");
    });
    await expect(checkSite("example.com", fetchImpl)).resolves.toEqual({ kind: "timeout" });
  });
});
