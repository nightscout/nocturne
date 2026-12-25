import { afterEach, expect, it, vi } from "vitest";

vi.mock("$app/env", () => ({ browser: true, dev: false, building: false, version: "test" }));

const { clockFacesClient, resetBrowserClients } = await import("./browser-clients");

afterEach(() => {
  resetBrowserClients();
  vi.unstubAllGlobals();
});

it("sends the clock's screen id in a header and keeps it out of the address", async () => {
  const fetch = vi.fn(async (_url: string, _init?: RequestInit) => new Response("[]"));
  vi.stubGlobal("window", { fetch });

  await clockFacesClient("screen-1").getGlucose("face-1", true);

  const [url, init] = fetch.mock.calls[0];
  const headers = new Headers(init?.headers);
  expect(headers.get("X-Clock-Screen")).toBe("screen-1");
  expect(headers.get("Accept")).toBe("application/json");
  expect(url).not.toContain("screen-1");
});
