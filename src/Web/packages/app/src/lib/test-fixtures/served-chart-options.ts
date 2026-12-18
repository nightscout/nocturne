import type { ChartOptionsDto } from "@nocturne/api-client";

/** What the API serves from `getChartOptions`, for tests that mount a clock face. */
export const servedChartOptions: ChartOptionsDto = {
  hours: [1, 3, 6, 12, 24],
  minutesAhead: [15, 30, 45, 60],
  predictionMinutes: [15, 30, 60, 120, 180, 240],
  defaultHours: 3,
  defaultMinutesAhead: 30,
  chartDefaults: {
    showIob: false,
    showCob: false,
    showBasal: false,
    showBolus: true,
    showCarbs: true,
    showDeviceEvents: false,
    showAlarms: false,
    showTrackers: false,
    showPredictions: false,
    lockToggles: true,
    showLegend: false,
    asBackground: false,
    predictionMinutes: 30,
    predictionDisplayMode: "cone",
    lineColorMode: "continuous",
    lineColor: "#22c55e",
  },
};
