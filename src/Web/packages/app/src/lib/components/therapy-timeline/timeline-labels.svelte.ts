import { ProfileAttribute } from "#lib/api/index.js";

export function attributeLabel(attribute: ProfileAttribute | undefined): string {
  switch (attribute) {
    case ProfileAttribute.Basal:
      return "Basal";
    case ProfileAttribute.Sensitivity:
      return "Sensitivity";
    case ProfileAttribute.CarbRatio:
      return "Carb ratio";
    case ProfileAttribute.TargetRange:
      return "Target";
    default:
      return "";
  }
}

/** The name of a profile that has none. */
export function defaultProfileName(): string {
  return "Default";
}
