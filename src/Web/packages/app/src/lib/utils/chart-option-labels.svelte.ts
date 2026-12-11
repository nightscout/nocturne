import { ChartColorMode, PredictionDisplayMode } from "@nocturne/api-client";

/** How the prediction display modes read in a list. Built per call, as `dataTypeLabels` is. */
function predictionModeLabels(): Record<`${PredictionDisplayMode}`, string> {
  return {
    [PredictionDisplayMode.Cone]: "Cone",
    [PredictionDisplayMode.Lines]: "Lines",
    [PredictionDisplayMode.Main]: "Main",
    // @wc-include
    [PredictionDisplayMode.Iob]: "IOB",
    [PredictionDisplayMode.Zt]: "Zero temp",
    // @wc-include
    [PredictionDisplayMode.Uam]: "UAM",
    // @wc-include
    [PredictionDisplayMode.Cob]: "COB",
  };
}

/**
 * The prediction display modes the chart's toggle group offers, with the short label and the hint
 * each shows.
 */
function predictionModeToggles(): Partial<
  Record<`${PredictionDisplayMode}`, { label: string; title: string }>
> {
  return {
    [PredictionDisplayMode.Cone]: {
      label: "Cone",
      title: "Cone of probabilities",
    },
    [PredictionDisplayMode.Lines]: {
      label: "Lines",
      title: "All prediction lines",
    },
    [PredictionDisplayMode.Iob]: {
      // @wc-include
      label: "IOB",
      title: "IOB only",
    },
    [PredictionDisplayMode.Zt]: {
      // @wc-include
      label: "ZT",
      title: "Zero temp",
    },
    [PredictionDisplayMode.Uam]: {
      // @wc-include
      label: "UAM",
      // @wc-include
      title: "UAM",
    },
  };
}

/** How the glucose line and point color modes read in a list. */
function colorModeLabels(): Record<`${ChartColorMode}`, string> {
  return {
    [ChartColorMode.Continuous]: "Continuous gradient",
    [ChartColorMode.Threshold]: "Threshold bands",
    [ChartColorMode.Single]: "Single color",
  };
}

export function predictionModeLabel(mode: `${PredictionDisplayMode}`): string {
  return predictionModeLabels()[mode];
}

/**
 * The toggle label and hint of a mode, or undefined when the chart's toggle group does not offer
 * it.
 */
export function predictionModeToggle(
  mode: `${PredictionDisplayMode}`
): { label: string; title: string } | undefined {
  return predictionModeToggles()[mode];
}

export function colorModeLabel(mode: `${ChartColorMode}`): string {
  return colorModeLabels()[mode];
}
