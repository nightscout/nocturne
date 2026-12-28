import { createRawSnippet } from "svelte";
import { render } from "vitest-browser-svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { EngineHost } from "water-ui";
import { page } from "$app/state";
import { AlertsProblemCause, SetupHubItemKey, SetupHubItemState } from "#lib/api/index.js";
import { page as screen } from "vitest/browser";
import { remoteQuery } from "#lib/test-stubs/remote-resource.js";
import { illustrations } from "#lib/stores/illustrations.svelte.js";
import GuidedLayout from "./+layout@.svelte";

const hub = vi.hoisted(() => ({ items: [] as unknown[] }));
vi.mock("#lib/api/generated/setupHubs.generated.remote.js", () => ({
  getSetupHub: () => remoteQuery(() => ({ items: hub.items })),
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

  it("warms the engine once the first-interaction window is over, on a page loaded directly", async () => {
    await render(GuidedLayout, { props: { children } });

    await vi.advanceTimersByTimeAsync(4900);
    expect(warm()).not.toHaveBeenCalled();

    await vi.advanceTimersByTimeAsync(100);
    expect(warm()).toHaveBeenCalledOnce();
  });

  it("cancels a scheduled warm-up when the layout is gone before the browser is idle", async () => {
    const pending = new Map<number, () => void>();
    let next = 0;
    vi.stubGlobal("requestIdleCallback", (callback: () => void) => {
      pending.set(++next, callback);
      return next;
    });
    vi.stubGlobal("cancelIdleCallback", (handle: number) => pending.delete(handle));
    const runIdle = async () => {
      const due = [...pending.values()];
      pending.clear();
      due.forEach((callback) => callback());
      await vi.advanceTimersByTimeAsync(0);
    };
    const { unmount } = await render(GuidedLayout, { props: { children } });

    await vi.advanceTimersByTimeAsync(5000);
    await runIdle();
    expect(warm()).not.toHaveBeenCalled();
    expect(pending.size).toBeGreaterThan(0);

    unmount();
    await runIdle();
    await vi.advanceTimersByTimeAsync(20_000);
    await runIdle();
    expect(warm()).not.toHaveBeenCalled();
  });

  it("says on the page of an item why its alerts are not sent, and offers no way to set it aside", async () => {
    vi.useRealTimers();
    (page.data as Record<string, unknown>).item = SetupHubItemKey.Alerts;
    hub.items = [
      {
        key: SetupHubItemKey.Alerts,
        state: SetupHubItemState.Open,
        canSetAside: false,
        alertsProblem: { cause: AlertsProblemCause.RelayPlanEnded, notSent: true, ruleName: "Low" },
      },
    ];
    await render(GuidedLayout, { props: { children } });

    const problem = screen.getByTestId("alerts-problem");
    await expect.element(problem).toMatchTextContent(/Not sending/);
    await expect
      .element(problem)
      .toMatchTextContent(/Low: The Nocturne Relay plan of this server has ended\./);
    expect(screen.getByRole("button", { name: "Not for me" }).elements()).toHaveLength(0);
    hub.items = [];
  });

  it("does not warm with illustrations off", async () => {
    illustrations.current = "off";
    await render(GuidedLayout, { props: { children } });

    await vi.advanceTimersByTimeAsync(20_000);
    expect(warm()).not.toHaveBeenCalled();
  });
});
