import type { SleepLane } from "./sleep-stages";

function laneLabels(): Record<SleepLane, string> {
  return {
    awake: "Awake",
    // @wc-include
    rem: "REM",
    light: "Light",
    deep: "Deep",
    unspecified: "Unspecified",
  };
}

export function sleepLaneLabel(lane: SleepLane): string {
  return laneLabels()[lane];
}
