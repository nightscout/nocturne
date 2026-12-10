import { DiabetesPopulation, type ClinicalTargets } from "@nocturne/api-client";
import { bgRange, formatNumber } from "./formatting.js";

/** A target group's full name. */
export function targetGroupLabel(group: DiabetesPopulation): string {
  switch (group) {
    case DiabetesPopulation.Elderly:
      return "Older or high risk";
    case DiabetesPopulation.PregnancyType1:
      return "Pregnancy, type 1";
    case DiabetesPopulation.Pregnancy:
      return "Pregnancy, type 2 or gestational";
    default:
      return "Type 1 or type 2, adult";
  }
}

/** A target group's name for a row of the People roster. */
export function targetGroupShortLabel(group: DiabetesPopulation): string {
  switch (group) {
    case DiabetesPopulation.Elderly:
      return "Older or high risk";
    case DiabetesPopulation.PregnancyType1:
      return "Pregnancy, type 1";
    case DiabetesPopulation.Pregnancy:
      return "Pregnancy, type 2 or gestational";
    default:
      return "Adult";
  }
}

/**
 * What the consensus sets for a target group, from the targets the API gives
 * for it.
 */
export function targetGroupDescription(targets: ClinicalTargets): string {
  const range =
    targets.targetLow != null && targets.targetHigh != null
      ? `Range ${bgRange(targets.targetLow, targets.targetHigh)}.`
      : "";
  const goal =
    targets.targetTIR == null
      ? "No goal for the time in range."
      : targets.maxTBR == null
        ? `Goal: more than ${formatNumber(targets.targetTIR)}% of the time in range.`
        : `Goal: more than ${formatNumber(targets.targetTIR)}% of the time in range, less than ${formatNumber(targets.maxTBR)}% below it.`;
  return [range, goal].filter(Boolean).join(" ");
}
