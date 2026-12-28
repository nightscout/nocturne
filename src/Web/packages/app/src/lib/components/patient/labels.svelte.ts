import {
  DiabetesType,
  BiologicalSex,
  DeviceCategory,
  AidAlgorithm,
  InsulinCategory,
  InsulinRole,
} from "#lib/api/index.js";

export function diabetesTypeLabels(): Record<DiabetesType, string> {
  return {
    [DiabetesType.Type1]: "Type 1",
    [DiabetesType.Type2]: "Type 2",
    [DiabetesType.LADA]: "LADA",
    [DiabetesType.MODY]: "MODY",
    [DiabetesType.Gestational]: "Gestational",
    [DiabetesType.Other]: "Other",
  };
}

export function biologicalSexLabels(): Record<BiologicalSex, string> {
  return {
    [BiologicalSex.Female]: "Female",
    [BiologicalSex.Male]: "Male",
  };
}

export function deviceCategoryLabels(): Record<DeviceCategory, string> {
  return {
    [DeviceCategory.InsulinPump]: "Insulin pump",
    // @wc-include
    [DeviceCategory.CGM]: "CGM",
    [DeviceCategory.GlucoseMeter]: "Glucose meter",
    [DeviceCategory.InsulinPen]: "Insulin pen",
    [DeviceCategory.SmartPen]: "Smart pen",
    [DeviceCategory.Uploader]: "Uploader",
  };
}

type NamedAlgorithm = Exclude<AidAlgorithm, AidAlgorithm.None | AidAlgorithm.Unknown>;

export function aidAlgorithmLabels(): Record<AidAlgorithm, string> {
  // @wc-ignore
  // Product names, the same in every language.
  const products: Record<NamedAlgorithm, string> = {
    [AidAlgorithm.OpenAps]: "OpenAPS",
    [AidAlgorithm.AndroidAps]: "AndroidAPS",
    [AidAlgorithm.Loop]: "Loop",
    [AidAlgorithm.Trio]: "Trio",
    [AidAlgorithm.IAPS]: "iAPS",
    [AidAlgorithm.ControlIQ]: "Control-IQ",
    [AidAlgorithm.CamAPSFX]: "CamAPS FX",
    [AidAlgorithm.Omnipod5Algorithm]: "Omnipod 5",
    [AidAlgorithm.MedtronicSmartGuard]: "SmartGuard",
  };
  return {
    ...products,
    [AidAlgorithm.None]: "None",
    [AidAlgorithm.Unknown]: "Unknown",
  };
}

export function insulinCategoryLabels(): Record<InsulinCategory, string> {
  return {
    [InsulinCategory.RapidActing]: "Rapid acting",
    [InsulinCategory.ShortActing]: "Short acting",
    [InsulinCategory.IntermediateActing]: "Intermediate acting",
    [InsulinCategory.LongActing]: "Long acting",
    [InsulinCategory.UltraLongActing]: "Ultra long acting",
    [InsulinCategory.Premixed]: "Premixed",
  };
}

export function insulinCategoryDescriptions(): Record<InsulinCategory, string> {
  return {
    [InsulinCategory.RapidActing]: "Examples: Humalog, NovoRapid, Fiasp",
    [InsulinCategory.ShortActing]: "Examples: Humulin R, Actrapid",
    [InsulinCategory.IntermediateActing]: "Examples: Humulin N, Insulatard",
    [InsulinCategory.LongActing]: "Examples: Lantus, Levemir",
    [InsulinCategory.UltraLongActing]: "Examples: Tresiba, Toujeo",
    [InsulinCategory.Premixed]: "Examples: NovoMix 30, Humalog Mix",
  };
}

export function insulinRoleLabels(): Record<InsulinRole, string> {
  return {
    [InsulinRole.Bolus]: "Bolus",
    [InsulinRole.Basal]: "Basal",
    [InsulinRole.Both]: "Both",
  };
}

export function insulinRoleDescriptions(): Record<InsulinRole, string> {
  return {
    [InsulinRole.Bolus]: "Used for meal and correction boluses",
    [InsulinRole.Basal]: "Used for background insulin coverage",
    [InsulinRole.Both]: "Used for both basal and bolus",
  };
}
