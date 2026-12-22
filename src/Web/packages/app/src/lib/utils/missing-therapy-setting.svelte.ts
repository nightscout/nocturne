import { resolve } from "$app/paths";
import { MissingTherapySetting as ChartMissingTherapySetting } from "@nocturne/charts/core";
import type { MissingTherapySetting, TherapyCalculation } from "#lib/api/index.js";
import { satisfiesScope } from "#lib/authorization/scopes.js";
import type { PillInfoItem } from "#lib/types/status-pills.js";

/** A missing setting by its wire value, so the API client's enum and the chart package's both fit. */
export type MissingTherapySettingValue = `${MissingTherapySetting}`;

interface TherapySettingFix {
  /** What to set and where. */
  help: string;
  /** The page where it is set. */
  href: string;
}

export interface MissingTherapySettingCopy {
  /** What is missing, for a label or a one-line value. */
  label: string;
  /** What is missing, as it reads inside a sentence: "Forecast off: {phrase} set". */
  phrase: string;
  /** Null for a reader who cannot set it. */
  fix: TherapySettingFix | null;
}

/**
 * The copy for a therapy setting the server says a calculation lacked, for a reader with the
 * `granted` scopes (`page.data.effectivePermissions`). Unknown scopes read as none.
 */
export function missingTherapySettingCopy(
  setting: MissingTherapySettingValue,
  granted: readonly string[] | undefined
): MissingTherapySettingCopy {
  return { ...missingSettingWords(setting), fix: therapySettingFix(setting, granted ?? []) };
}

function missingSettingWords(
  setting: MissingTherapySettingValue
): Pick<MissingTherapySettingCopy, "label" | "phrase"> {
  switch (setting) {
    case "insulin_action_time":
      return { label: "No insulin action time", phrase: "no insulin action time" };
    case "carb_ratio":
      return { label: "No carb ratio", phrase: "no carb ratio" };
    case "absorption_rate":
      return { label: "No carbs absorbed per hour", phrase: "no carbs absorbed per hour" };
    case "sensitivity":
      return { label: "No insulin sensitivity", phrase: "no insulin sensitivity" };
    case "basal_schedule":
      return { label: "No basal rates", phrase: "no basal rates" };
    case "targets":
      return { label: "No target range", phrase: "no target range" };
  }
}

/**
 * The server takes every one of these settings under `therapy.readwrite`. Devices is a guided setup
 * page, which opens only for full access, so any other writer sets the insulin in the patient
 * record.
 */
function therapySettingFix(
  setting: MissingTherapySettingValue,
  granted: readonly string[]
): TherapySettingFix | null {
  if (!satisfiesScope(granted, "therapy.readwrite")) return null;

  const profile = resolve("/(authenticated)/settings/profile");
  const patient = resolve("/(authenticated)/settings/patient");
  switch (setting) {
    case "insulin_action_time":
      return satisfiesScope(granted, "*")
        ? {
            help: "Set a rapid-acting insulin and its action time in Devices.",
            href: resolve("/(unauthenticated)/setup/(guided)/devices"),
          }
        : {
            help: "Set a rapid-acting insulin and its action time in the patient record.",
            href: patient,
          };
    case "carb_ratio":
      return { help: "Set a carb ratio in the therapy profile.", href: profile };
    case "absorption_rate":
      return {
        help: "Set the carbs absorbed per hour in the patient record.",
        href: `${patient}#carb-absorption-rate`,
      };
    case "sensitivity":
      return { help: "Set the insulin sensitivity in the therapy profile.", href: profile };
    case "basal_schedule":
      return { help: "Set the basal rates in the therapy profile.", href: profile };
    case "targets":
      return { help: "Set the target range in the therapy profile.", href: profile };
  }
}

/** The labels of several missing settings, as one line. */
export function missingSettingLabels(settings: readonly MissingTherapySettingValue[]): string {
  return settings.map((setting) => missingSettingWords(setting).label).join("; ");
}

/** A status pill's rows for the settings its value lacks, as a reader with `granted` sees them. */
export function missingSettingInfo(
  settings: readonly MissingTherapySettingValue[],
  granted: readonly string[] | undefined
): PillInfoItem[] {
  return settings.map((setting) => {
    const { label, fix } = missingTherapySettingCopy(setting, granted);
    return { label, value: fix?.help ?? "" };
  });
}

/** The settings missing from either window, in the server's order. */
export function missingInEither(
  a: readonly ChartMissingTherapySetting[],
  b: readonly ChartMissingTherapySetting[]
): ChartMissingTherapySetting[] {
  return Object.values(ChartMissingTherapySetting).filter((s) => a.includes(s) || b.includes(s));
}

/** The name of a place that shows a calculation a missing setting turns off. */
export function therapyCalculationLabel(calculation: `${TherapyCalculation}`): string {
  switch (calculation) {
    case "insulin_on_board_chart":
      return "Insulin on board on the chart";
    case "insulin_on_board_retrospective":
      return "Insulin on board in the retrospective";
    case "insulin_on_board_widget":
      return "Insulin on board on the dashboard";
    case "carbs_on_board_chart":
      return "Carbs on board on the chart";
    case "carbs_on_board_retrospective":
      return "Carbs on board in the retrospective";
    case "carbs_on_board_widget":
      return "Carbs on board on the dashboard";
    case "forecast":
      return "Glucose forecast";
    case "compression_low_detection":
      return "Compression low detection";
  }
}
