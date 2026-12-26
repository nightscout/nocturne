import { AidConfigurationPart, type AidConfigurationChange } from "#lib/api/index.js";
import {
  bgLabel,
  bgText,
  formatGlucoseDelta,
  formatLocale,
  typedPercent,
} from "#lib/utils/formatting.js";
import { glucoseUnits } from "#lib/stores/appearance-store.svelte.js";

type Quantity =
  | "insulin"
  | "basalRate"
  | "carbs"
  | "minutes"
  | "hours"
  | "percent"
  | "glucose"
  | "glucoseChange"
  | "glucosePerFiveMinutes";

interface SettingText {
  label: string;
  quantity?: Quantity;
}

/**
 * The settings in the order the page lists them, by the name AAPS stores them under, with the names
 * AAPS shows.
 */
export function aidSettings(): Record<string, SettingText> {
  return {
    simple_mode: { label: "Simple mode" },
    age: { label: "Patient type" },
    treatmentssafety_maxbolus: { label: "Maximum bolus", quantity: "insulin" },
    treatmentssafety_maxcarbs: { label: "Maximum carbs", quantity: "carbs" },
    openapsma_max_basal: { label: "Maximum basal rate", quantity: "basalRate" },
    openapsma_max_iob: { label: "Maximum IOB for AMA", quantity: "insulin" },
    openapsmb_max_iob: { label: "Maximum IOB for SMB", quantity: "insulin" },
    openapsama_max_daily_safety_multiplier: { label: "Max daily safety multiplier" },
    openapsama_current_basal_safety_multiplier: { label: "Current basal safety multiplier" },
    lgsThreshold: { label: "Low glucose suspend threshold", quantity: "glucose" },

    use_smb: { label: "SMB" },
    use_uam: { label: "Unannounced meals (UAM)" },
    enableSMB_always: { label: "SMB always" },
    enableSMB_with_COB: { label: "SMB with carbs on board" },
    enableSMB_after_carbs: { label: "SMB after carbs" },
    enableSMB_with_temptarget: { label: "SMB with a low temporary target" },
    enableSMB_with_high_temptarget: { label: "SMB with a high temporary target" },
    "Enable alternative activation of SMB always": { label: "SMB on even targets" },
    smbinterval: { label: "SMB interval", quantity: "minutes" },
    smbmaxminutes: { label: "Maximum minutes of basal in an SMB", quantity: "minutes" },
    uamsmbmaxminutes: { label: "Maximum minutes of basal in an SMB for UAM", quantity: "minutes" },
    carbsReqThreshold: { label: "Carbs required threshold", quantity: "carbs" },

    openapsama_useautosens: { label: "Autosens" },
    autosens_min: { label: "Minimum autosens ratio" },
    autosens_max: { label: "Maximum autosens ratio" },
    openapsama_autosens_period: { label: "Autosens period", quantity: "hours" },
    autosens_adjust_targets: { label: "Autosens adjusts targets" },
    sensitivity_raises_target: { label: "Sensitivity raises the target" },
    resistance_lowers_target: { label: "Resistance lowers the target" },
    high_temptarget_raises_sensitivity: { label: "High temporary target raises sensitivity" },
    low_temptarget_lowers_sensitivity: { label: "Low temporary target lowers sensitivity" },
    half_basal_exercise_target: { label: "Half basal exercise target", quantity: "glucose" },
    use_dynamic_sensitivity: { label: "Dynamic ISF" },
    dynisf_adjust_sensitivity: { label: "Dynamic ISF adjusts sensitivity" },
    DynISFAdjust: { label: "Dynamic ISF adjustment factor", quantity: "percent" },

    openapsama_enable_autoISF: { label: "Auto ISF" },
    autoISF_min: { label: "Minimum Auto ISF ratio" },
    autoISF_max: { label: "Maximum Auto ISF ratio" },
    bgAccel_ISF_weight: { label: "ISF weight for faster glucose change" },
    bgBrake_ISF_weight: { label: "ISF weight for slower glucose change" },
    lower_ISFrange_weight: { label: "ISF weight below target" },
    higher_ISFrange_weight: { label: "ISF weight above target" },
    pp_ISF_weight: { label: "ISF weight after a meal" },
    dura_ISF_weight: { label: "ISF weight for a long high" },
    iob_threshold_percent: { label: "IOB threshold for SMB", quantity: "percent" },
    openapsama_smb_delivery_ratio: { label: "SMB delivery ratio" },
    openapsama_smb_delivery_ratio_min: { label: "Minimum SMB delivery ratio" },
    openapsama_smb_delivery_ratio_max: { label: "Maximum SMB delivery ratio" },
    openapsama_smb_delivery_ratio_bg_range: {
      label: "Glucose range of the SMB delivery ratio",
      quantity: "glucoseChange",
    },
    openapsama_smb_max_range_extension: { label: "SMB maximum range extension" },

    always_use_shortavg: { label: "Always use the short average change" },
    openapsama_min_5m_carbimpact: {
      label: "Minimum carb impact for AMA",
      quantity: "glucosePerFiveMinutes",
    },
    openaps_smb_min_5m_carbimpact: {
      label: "Minimum carb impact for SMB",
      quantity: "glucosePerFiveMinutes",
    },
    bolussnooze_dia_divisor: { label: "Bolus snooze DIA divisor" },
    absorption_cutoff: { label: "Carb absorption cutoff", quantity: "hours" },
    absorption_maxtime: { label: "Maximum carb absorption time", quantity: "hours" },
    insulin_oref_peak: { label: "Insulin peak time", quantity: "minutes" },

    boluswizard_percentage: { label: "Bolus calculator percentage", quantity: "percent" },
    key_reset_boluswizard_percentage_time: {
      label: "Glucose age that resets the bolus calculator percentage",
      quantity: "minutes",
    },
    active_plugin_calibration: { label: "Calibration" },
  };
}

/** The names of plugins and patient types, by what AAPS sends for them. */
export function aidValueNames(): Record<string, string> {
  return {
    OpenAPSAMAPlugin: "OpenAPS AMA",
    OpenAPSSMBPlugin: "OpenAPS SMB",
    OpenAPSAutoISFPlugin: "Auto ISF",
    SensitivityAAPSPlugin: "Sensitivity AAPS",
    SensitivityOref1Plugin: "Sensitivity Oref1",
    SensitivityWeightedAveragePlugin: "Sensitivity weighted average",
    InsulinOrefRapidActingPlugin: "Rapid-acting Oref",
    InsulinOrefUltraRapidActingPlugin: "Ultra-rapid Oref",
    InsulinOrefFreePeakPlugin: "Free-peak Oref",
    InsulinLyumjevPlugin: "Lyumjev",
    AvgSmoothingPlugin: "Average smoothing",
    ExponentialSmoothingPlugin: "Exponential smoothing",
    UnscentedKalmanFilterPlugin: "Unscented Kalman filter",
    NoSmoothingPlugin: "No smoothing",
    LinearCalibrationPlugin: "Linear calibration",
    NoCalibrationPlugin: "No calibration",
    child: "Child",
    teenage: "Teenager",
    adult: "Adult",
    resistantadult: "Insulin-resistant adult",
    pregnant: "Pregnancy",
  };
}

export function aidPartLabel(part: AidConfigurationPart | undefined): string {
  switch (part) {
    case AidConfigurationPart.Version:
      return "AAPS version";
    case AidConfigurationPart.Aps:
      return "Algorithm";
    case AidConfigurationPart.Sensitivity:
      return "Sensitivity detection";
    case AidConfigurationPart.Insulin:
      return "Insulin type";
    case AidConfigurationPart.Smoothing:
      return "Glucose smoothing";
    case AidConfigurationPart.Pump:
      return "Pump";
    default:
      return "";
  }
}

export function aidChangeLabel(change: AidConfigurationChange): string {
  return change.setting == null ? aidPartLabel(change.part) : aidSettingLabel(change.setting);
}

/** A setting without a label shows the name AAPS stores it under. */
export function aidSettingLabel(setting: string): string {
  return aidSettings()[setting]?.label ?? setting;
}

/** A value of a part, or of the setting it names, with its unit. */
export function aidValueText(value: unknown, setting?: string | null): string {
  if (typeof value === "boolean") return value ? "On" : "Off";
  if (typeof value !== "number") return aidValueNames()[String(value)] ?? String(value);

  const number = value.toLocaleString(formatLocale(), { maximumFractionDigits: 6 });
  switch (setting == null ? undefined : aidSettings()[setting]?.quantity) {
    case "insulin":
      return `${number} U`;
    case "basalRate":
      return `${number} U/h`;
    case "carbs":
      return `${number} g`;
    case "minutes":
      return `${number} min`;
    case "hours":
      return `${number} h`;
    case "percent":
      return typedPercent(value);
    case "glucose":
      return `${bgText(value)} ${bgLabel()}`;
    case "glucoseChange":
      return `${formatGlucoseDelta(value, glucoseUnits.current, false)} ${bgLabel()}`;
    case "glucosePerFiveMinutes":
      return `${formatGlucoseDelta(value, glucoseUnits.current, false)} ${bgLabel()} per 5 min`;
    default:
      return number;
  }
}
