import { createRawSnippet } from "svelte";
import { render } from "vitest-browser-svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { EngineHost } from "water-ui";
import { page } from "$app/state";
import { SetupHubItemKey } from "#lib/api/index.js";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { illustrations } from "#lib/stores/illustrations.svelte.js";
import GuidedLayout from "./+layout@.svelte";

vi.mock("#lib/api/generated/setupHubs.generated.remote.js", () => ({
  getSetupHub: () => remoteQuery(() => ({ items: [] })),
  setSetupHubItemState: vi.fn(),
}));
vi.mock("#lib/api/generated/tenantSettings.generated.remote.js", () => ({
  getPatientRelationship: () => remoteQuery(() => ({})),
}));

const BASE = new Date("2026-09-21T12:00:00Z").getTime();
const children = createRawSnippet(() => ({ render: () => "<p>body</p>" }));

describe("guided setup layout", () => {
  const warm = () => vi.mocked(EngineHost.prototype.warm);

  beforeEach(() => {
    vi.spyOn(EngineHost.prototype, "warm").mockResolvedValue(true).mockClear();
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout", "Date"] });
    vi.stubGlobal("requestIdleCallback", (callback: () => void) => {
      queueMicrotask(callback);
      return 1;
    });
    vi.stubGlobal("cancelIdleCallback", () => {});
    vi.setSystemTime(BASE);
    vi.spyOn(performance, "now").mockImplementation(() => Date.now() - BASE);
    (page.data as Record<string, unknown>).item = SetupHubItemKey.About;
  });

  afterEach(() => {
    illustrations.current = "animated";
    vi.useRealTimers();
    vi.unstubAllGlobals();
  });

  it("warms the engine once the first-interaction window is over, so a page loaded directly plays its artwork", async () => {
    render(GuidedLayout, { props: { children } });

    await vi.advanceTimersByTimeAsync(4900);
    expect(warm()).not.toHaveBeenCalled();

    await vi.advanceTimersByTimeAsync(100);
    expect(warm()).toHaveBeenCalledOnce();
  });

  it("does not warm with illustrations off", async () => {
    illustrations.current = "off";
    render(GuidedLayout, { props: { children } });

    await vi.advanceTimersByTimeAsync(20_000);
    expect(warm()).not.toHaveBeenCalled();
  });
});
