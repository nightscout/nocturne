import { afterEach, describe, expect, it, vi } from "vitest";
import { render } from "vitest-browser-svelte";

const shell = vi.hoisted(() => ({ props: undefined as undefined | { engine: { nowMinute: number } } }));

vi.mock("#lib/components/dashboard/glucose-chart/GlucoseChartShell.svelte", () => ({
  default: (_anchor: unknown, props: { engine: { nowMinute: number } }) => {
    shell.props = props;
  },
}));

import ClockChart from "./ClockChart.svelte";

const MINUTE = 60_000;

describe("ClockChart", () => {
  afterEach(() => {
    vi.useRealTimers();
    shell.props = undefined;
  });

  function renderChart() {
    return render(ClockChart, { props: { chartConfig: undefined, hours: undefined, glucoseUnits: "mg/dl" } });
  }

  it("moves the window's end on to each new minute, checking every thirty seconds", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    vi.setSystemTime(new Date(2026, 10, 30, 10, 0, 40));
    renderChart();
    const first = shell.props!.engine.nowMinute;
    expect(first).toBe(new Date(2026, 10, 30, 10, 0, 0).getTime());

    await vi.advanceTimersByTimeAsync(29_000);
    expect(shell.props!.engine.nowMinute).toBe(first);
    await vi.advanceTimersByTimeAsync(1_000);
    expect(shell.props!.engine.nowMinute).toBe(first + MINUTE);
    await vi.advanceTimersByTimeAsync(60_000);
    expect(shell.props!.engine.nowMinute).toBe(first + 2 * MINUTE);
  });

  it("holds no timer once it is gone", async () => {
    vi.useFakeTimers({ toFake: ["setInterval", "clearInterval", "Date"] });
    const screen = renderChart();
    expect(vi.getTimerCount()).toBe(1);

    await screen.unmount();

    expect(vi.getTimerCount()).toBe(0);
  });
});
