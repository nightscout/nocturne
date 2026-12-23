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

/** Where a therapy profile that is read-only here comes from. */
export interface ProfileManager {
  /** The app that manages it. Null when the profile does not say. */
  app: string | null;
  /** An import brought the profile, so no app is known to manage it now. */
  imported: boolean;
  profileName: string | null;
}

/** A person entered the profile in use here, so they set its values here. */
export interface EnteredHere {
  enteredHere: true;
  profileName: string | null;
}

/**
 * How a component learns who manages the profile: `activeProfileManager` in the app, which asks the
 * server. A component that the browser extension also renders takes it as a prop, because the
 * extension has no remote functions.
 */
export type ProfileManagerReader = (
  settings: readonly MissingTherapySettingValue[],
  granted: readonly string[] | undefined
) => ProfileManager | EnteredHere | "nobody" | undefined;

interface ProfileView {
  text: string;
  href: string;
}

export interface MissingTherapySettingCopy {
  /** What is missing, for a label or a one-line value. */
  label: string;
  /** The sentence for a forecast this setting turns off. */
  forecastOff: string;
  /** Null for a reader who cannot set it, and unless the setting is known to be set here. */
  fix: TherapySettingFix | null;
  /** That the profile came from elsewhere without the setting; null unless that is known. */
  managed: string | null;
  /**
   * What a reader who can change therapy settings does about a setting of a profile that is
   * read-only here, with a link to the profile, where they can copy it.
   */
  view: ProfileView | null;
}

/**
 * The copy for a therapy setting the server says a calculation lacked, for a reader with the
 * `granted` scopes (`page.data.effectivePermissions`). Unknown scopes read as none. `manager` is
 * the answer of `activeProfileManager`: "nobody" while there is no profile, null for a profile that
 * is set here, undefined while that is not known.
 */
export function missingTherapySettingCopy(
  setting: MissingTherapySettingValue,
  granted: readonly string[] | undefined,
  manager: ProfileManager | EnteredHere | "nobody" | undefined
): MissingTherapySettingCopy {
  const words = missingSettingWords(setting);
  const scopes = granted ?? [];
  if (isProfileSetting(setting)) {
    if (manager === "nobody") {
      return { ...words, fix: enterProfile(scopes), managed: null, view: null };
    }
    if (manager === undefined || !("enteredHere" in manager)) {
      return {
        ...words,
        fix: null,
        managed: manager ? notSent(setting, manager) : null,
        view: satisfiesScope(scopes, "therapy.readwrite") ? profileView(manager) : null,
      };
    }
  }

  const profileName =
    typeof manager === "object" && "enteredHere" in manager ? manager.profileName : null;
  return {
    ...words,
    fix: therapySettingFix(setting, scopes, profileName),
    managed: null,
    view: null,
  };
}

type ProfileSetting = Exclude<
  MissingTherapySettingValue,
  "insulin_action_time" | "absorption_rate"
>;

/**
 * Whether only the therapy profile holds the setting. The server falls back to the primary insulin
 * for the action time and to the patient record for the carbs absorbed per hour, so a person can
 * set those two here whoever manages the profile.
 */
export function isProfileSetting(setting: MissingTherapySettingValue): setting is ProfileSetting {
  return setting !== "insulin_action_time" && setting !== "absorption_rate";
}

function missingSettingWords(
  setting: MissingTherapySettingValue
): Pick<MissingTherapySettingCopy, "label" | "forecastOff"> {
  switch (setting) {
    case "insulin_action_time":
      return {
        label: "No insulin action time",
        forecastOff: "Forecast off: no insulin action time set.",
      };
    case "carb_ratio":
      return { label: "No carb ratio", forecastOff: "Forecast off: no carb ratio set." };
    case "absorption_rate":
      return {
        label: "No carbs absorbed per hour",
        forecastOff: "Forecast off: no carbs absorbed per hour set.",
      };
    case "sensitivity":
      return {
        label: "No insulin sensitivity",
        forecastOff: "Forecast off: no insulin sensitivity set.",
      };
    case "basal_schedule":
      return { label: "No basal rates", forecastOff: "Forecast off: no basal rates set." };
    case "targets":
      return { label: "No target range", forecastOff: "Forecast off: no target range set." };
  }
}

/** Guided setup takes a profile while there is none, and opens only for full access. */
function enterProfile(granted: readonly string[]): TherapySettingFix | null {
  return satisfiesScope(granted, "*")
    ? {
        help: "Enter a therapy profile.",
        href: resolve("/(unauthenticated)/setup/(guided)/therapy"),
      }
    : null;
}

function profileView(manager: ProfileManager | undefined): ProfileView {
  return { text: readOnlyAdvice(manager), href: profileHref(manager?.profileName) };
}

/** The profile page, open on the profile in use, which a switch can make another than the default. */
function profileHref(profileName: string | null | undefined): string {
  const profile = resolve("/(authenticated)/settings/profile");
  return profileName ? `${profile}?name=${encodeURIComponent(profileName)}` : profile;
}

/**
 * An app can manage a profile and never send a setting (MyLife sends basal rates only), so the copy
 * is named too.
 */
function readOnlyAdvice(manager: ProfileManager | undefined): string {
  if (!manager) return "View the therapy profile.";
  if (manager.imported) return "Copy the profile to set the value in Nocturne.";
  return manager.app
    ? `Set the value in ${manager.app}, or copy the profile to set it in Nocturne.`
    : "Set the value in that app, or copy the profile to set it in Nocturne.";
}

function notSent(setting: ProfileSetting, { app, imported }: ProfileManager): string {
  switch (setting) {
    case "carb_ratio":
      if (imported) return "This profile was imported without a carb ratio.";
      return app
        ? `${app} manages this profile and did not send a carb ratio.`
        : "Another app manages this profile and did not send a carb ratio.";
    case "sensitivity":
      if (imported) return "This profile was imported without an insulin sensitivity.";
      return app
        ? `${app} manages this profile and did not send an insulin sensitivity.`
        : "Another app manages this profile and did not send an insulin sensitivity.";
    case "basal_schedule":
      if (imported) return "This profile was imported without basal rates.";
      return app
        ? `${app} manages this profile and did not send basal rates.`
        : "Another app manages this profile and did not send basal rates.";
    case "targets":
      if (imported) return "This profile was imported without a target range.";
      return app
        ? `${app} manages this profile and did not send a target range.`
        : "Another app manages this profile and did not send a target range.";
  }
}

/**
 * The server takes every one of these settings under `therapy.readwrite`. Devices is a guided setup
 * page, which opens only for full access, so any other writer sets the insulin in the patient
 * record.
 */
function therapySettingFix(
  setting: MissingTherapySettingValue,
  granted: readonly string[],
  profileName: string | null
): TherapySettingFix | null {
  if (!satisfiesScope(granted, "therapy.readwrite")) return null;

  const profile = profileHref(profileName);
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
  granted: readonly string[] | undefined,
  manager: ProfileManager | EnteredHere | "nobody" | undefined
): PillInfoItem[] {
  return settings.map((setting) => {
    const { label, fix, managed, view } = missingTherapySettingCopy(setting, granted, manager);
    if (view) {
      return { label, value: managed ? `${managed} ${view.text}` : view.text, href: view.href };
    }
    return { label, value: managed ?? fix?.help ?? "" };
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
