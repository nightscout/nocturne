import { render } from "vitest-browser-svelte";
import { page } from "vitest/browser";
import { describe, it, expect, vi } from "vitest";
import { AlertReplayEventKind, AlertRuleSeverity } from "@nocturne/api-client";
import PlaybackStrip from "./PlaybackStrip.svelte";

const WINDOW_START = new Date("2025-01-01T00:00:00Z").getTime();
const WINDOW_END = new Date("2025-01-01T24:00:00Z").getTime();

function defaultProps() {
  return {
    playing: false,
    playPct: 50,
    maxPct: 60,
    currentDate: new Date(WINDOW_START + (WINDOW_END - WINDOW_START) / 2),
    speed: 1,
    events: [
      { tMs: WINDOW_START + 1_000_000, severity: "warning", ruleId: "r1" },
      { tMs: WINDOW_START + 5_000_000, severity: "critical", ruleId: "r2" },
      { tMs: WINDOW_START + 9_000_000, severity: "info", ruleId: "r3" },
    ],
    spans: [
      {
        ruleId: "r1",
        severity: AlertRuleSeverity.Warning,
        silent: false,
        startMs: WINDOW_START + (WINDOW_END - WINDOW_START) / 4,
        endMs: WINDOW_START + (WINDOW_END - WINDOW_START) / 2,
        open: false,
      },
      {
        ruleId: "r2",
        severity: AlertRuleSeverity.Critical,
        silent: false,
        startMs: WINDOW_START + ((WINDOW_END - WINDOW_START) * 3) / 4,
        endMs: WINDOW_END,
        open: true,
      },
    ],
    windowStartMs: WINDOW_START,
    windowEndMs: WINDOW_END,
    onPlayPause: () => {},
    onReset: () => {},
    onSeek: (_: number) => {},
  };
}

describe("PlaybackStrip", () => {
  it("renders one tick per event", async () => {
    await render(PlaybackStrip, { props: defaultProps() });
    const ticks = document.querySelectorAll('[data-testid="event-tick"]');
    expect(ticks.length).toBe(3);
  });

  it("draws each alert as a bar from its start to its end, and one still active to the edge", async () => {
    await render(PlaybackStrip, { props: defaultProps() });
    const bars = Array.from(document.querySelectorAll('[data-testid="event-span"]'));

    expect(
      bars.map((bar) => ["data-rule-id", "x", "width", "data-open"].map((a) => bar.getAttribute(a)))
    ).toEqual([
      ["r1", "25", "25", "false"],
      ["r2", "75", "25", "true"],
    ]);
  });

  it("draws an end shorter than the full height, as both ways an alert can end", async () => {
    const at = WINDOW_START + 1_000_000;
    const events = [AlertReplayEventKind.Closed, AlertReplayEventKind.AutoResolved].map((kind) => ({
      tMs: at,
      severity: "warning",
      ruleId: "r1",
      kind,
    }));
    await render(PlaybackStrip, { props: { ...defaultProps(), events } });

    const ticks = Array.from(document.querySelectorAll('[data-testid="event-tick"]'));
    expect(ticks.map((t) => t.getAttribute("y1"))).toEqual(["8", "8"]);
  });

  it("dims ticks past the playhead", async () => {
    // Push playhead to 0 → all ticks should be dimmed.
    await render(PlaybackStrip, { props: { ...defaultProps(), playPct: 0 } });
    const ticks = Array.from(
      document.querySelectorAll<SVGLineElement>('[data-testid="event-tick"]')
    );
    expect(ticks.length).toBe(3);
    for (const t of ticks) {
      expect(t.getAttribute("opacity")).toBe("0.35");
    }
  });

  it("calls onSeek when the strip is clicked", async () => {
    const onSeek = vi.fn();
    await render(PlaybackStrip, { props: { ...defaultProps(), onSeek } });

    const strip = document.querySelector<SVGSVGElement>('[data-testid="playback-tick-strip"]');
    expect(strip).not.toBeNull();
    const rect = strip!.getBoundingClientRect();
    const ev = new PointerEvent("pointerdown", {
      clientX: rect.left + rect.width / 4,
      clientY: rect.top + rect.height / 2,
      bubbles: true,
    });
    strip!.dispatchEvent(ev);
    expect(onSeek).toHaveBeenCalledTimes(1);
    const arg = onSeek.mock.calls[0][0];
    expect(arg).toBeGreaterThanOrEqual(20);
    expect(arg).toBeLessThanOrEqual(30);
  });

  it("renders the play button label by playing state", async () => {
    await render(PlaybackStrip, { props: { ...defaultProps(), playing: false } });
    await expect.element(page.getByLabelText("Play", { exact: true })).toBeVisible();
  });

  it("renders the pause label while playing", async () => {
    await render(PlaybackStrip, { props: { ...defaultProps(), playing: true } });
    await expect.element(page.getByLabelText("Pause", { exact: true })).toBeVisible();
  });
});
