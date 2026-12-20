/**
 * Appearance Store - Unified store for all appearance settings
 *
 * Per-user display preferences (units, time format, theme, prediction, chart style, widgets) are
 * backed by a `SyncedPref`: it keeps the reactive `.current` API of runed's PersistedState, but
 * additionally
 *
 * - hydrates from the `nocturne-prefs` and units cookies / legacy per-key localStorage,
 * - mirrors every change into those cookies so a returning device hydrates synchronously at module
 *   load (before first paint), avoiding a wait on the session/API round-trip, and
 * - writes through to the backend user-preferences endpoint (injected callback) so a user's choices
 *   follow them across devices and tenants.
 *
 * SSR note: this module's `$state` is shared across requests on the server, so it is NEVER mutated
 * server-side — the cookie is read and applied only in the browser (`if (browser)` at module load).
 * Server-side reads instead resolve from the per-request preference context the root layout
 * provides (see `setPreferencesContext`), so SSR emits the same units/formats hydration will.
 *
 * Language keeps its own dedicated cookie + backend path (used by SSR locale resolution), so it
 * travels in the request context's own slot rather than as a field of the preferences blob.
 */

import { enumValue } from "#lib/components/ui/enum-value.js";
import { browser } from "$app/env";
import { getContext, setContext } from "svelte";
import { PersistedState } from "runed";
import { setMode, mode, userPrefersMode } from "mode-watcher";
import supportedLocales from "@nocturne/locales";
import {
  A1cNamePreference,
  A1cUnitsPreference,
  CarbRatioFormatPreference,
  ChartAreaMode,
  ChartColorMode,
  ColorThemePreference,
  EnergyUnitPreference,
  GlucoseRangePalettePreference,
  GlucoseUnitsPreference,
  LegacyConsumableKind,
  PredictionDisplayMode as PredictionDisplayModeName,
  RegionFormatPreference,
  TimeFormatPreference,
  WidgetId,
  type DashboardRailPreference,
  type UserDisplayPreferences,
} from "@nocturne/api-client";
import {
  DEFAULT_CHART_COLOR_MODE,
  DEFAULT_CHART_LINE_COLOR,
  DEFAULT_PREDICTION_DISPLAY_MODE,
  DEFAULT_PREDICTION_MINUTES,
} from "./chart-defaults";
import { DEFAULT_TOP_WIDGETS } from "../components/dashboard/top-widget-ids";
import { parseRailPreference } from "../components/status-pills/rail";
import { weekStartName } from "../components/calendar/calendar-date";
import { resolveCookieDomain } from "../utils/tenant-host";
import { isOneOf, isRecord } from "../utils/type-guards";
import { isWrappedHostDocument } from "../wrapped-host-document";
import { type ColorTheme, type GlucoseRangePalette } from "./appearance-values";

/** The unit food energy is shown in. */
type EnergyUnit = `${EnergyUnitPreference}`;

// ==========================================
// Type Definitions
// ==========================================

export type { ColorTheme, GlucoseRangePalette };

const COLOR_SCHEMES = ["system", "light", "dark"] as const;

/** Color scheme - light/dark mode preference */
export type ColorScheme = (typeof COLOR_SCHEMES)[number];

/** Glucose units preference */
export type GlucoseUnits = `${GlucoseUnitsPreference}`;

/** Time format preference */
export type TimeFormat = `${TimeFormatPreference}`;

export type A1cName = `${A1cNamePreference}`;

export type A1cUnits = `${A1cUnitsPreference}`;

export type CarbRatioFormat = `${CarbRatioFormatPreference}`;

/**
 * Regional format: a BCP-47 tag driving date ordering, month/weekday names and the first day of the
 * week. Empty string follows the display language. Labels are derived at render time from
 * `Intl.DisplayNames` plus a sample date.
 */
export type RegionFormat = `${RegionFormatPreference}`;

/** Supported locale type - derived from supportedLocales.json */
export type SupportedLocale = (typeof supportedLocales)[number];

// ==========================================
// Synced preference infrastructure
// ==========================================

/**
 * Cookie mirroring the per-user synced preferences, written and read client-side for synchronous
 * hydration.
 */
export const PREFS_COOKIE_NAME = "nocturne-prefs";
const PREFS_COOKIE_MAX_AGE = 31536000; // 1 year

/**
 * Cookie holding this device's glucose units, apart from the rest of its preferences because a
 * tenant has default units of its own. It is host-only, so a choice made on one tenant's host is
 * never read on another's, where it would hide that tenant's default. A host with no tenant keeps
 * one of its own too, which no tenant host is sent.
 */
export const UNITS_COOKIE_NAME = "nocturne-glucose-units";

/** The type-independent face of a `SyncedPref`, so prefs of every type share one registry. */
interface SyncedEntry {
  hydrateFrom(prefs: UserDisplayPreferences): void;
  presentFrom(prefs: UserDisplayPreferences): void;
  fallBackTo(prefs: UserDisplayPreferences): void;
  hydrateJson(json: string): void;
}

/** Registry of synced prefs by their localStorage key — powers cross-tab sync. */
// eslint-disable-next-line svelte/prefer-svelte-reactivity -- module-level registry; nothing renders from it
const syncedRegistry = new Map<string, SyncedEntry>();

const PREFERENCES_CONTEXT_KEY = "nocturne:app:display-preferences";

/**
 * One request's preference sources: the display-preference payloads, highest precedence first and
 * each contributing only the fields it defines, plus the display language, which is stored apart
 * from the blob and so gets its own slot.
 */
export interface RequestPreferences {
  layers: UserDisplayPreferences[];
  language?: SupportedLocale;
}

/**
 * Publish this request's preference sources for the duration of one server render. The store's
 * `$state` is module-scoped and so shared by every concurrent SSR request; reading preferences from
 * component context instead is what keeps one user's units out of another's HTML. Every source
 * mirrors the browser's own resolution order, so SSR output equals the first client render.
 */
export function setPreferencesContext(preferences: () => RequestPreferences): void {
  setContext(PREFERENCES_CONTEXT_KEY, preferences);
}

function requestPreferences(): RequestPreferences | null {
  try {
    return getContext<(() => RequestPreferences) | undefined>(PREFERENCES_CONTEXT_KEY)?.() ?? null;
  } catch {
    // getContext throws outside a component — server loads and module scope have no request.
    return null;
  }
}

/**
 * Backend write-through callback, injected by the app (kept out of this module so the store never
 * imports a server remote directly — mirrors setLanguage's design).
 */
let writeThrough: ((prefs: UserDisplayPreferences) => unknown) | null = null;

/**
 * Register the backend write-through used to persist synced preferences per-user; null withdraws
 * it.
 */
export function registerPreferencesWriteThrough(
  fn: ((prefs: UserDisplayPreferences) => unknown) | null
): void {
  writeThrough = fn;
}

/** Injected rather than derived: BASE_DOMAIN reaches the browser only through layout data. */
let preferenceCookieDomain: string | null = null;

/**
 * Scope preference cookies to the base domain, and rewrite the ones this document already wrote
 * host-scoped: cookies are written at module load, before the layout can supply the domain. The
 * units cookie stays host-only (see {@link UNITS_COOKIE_NAME}).
 */
export function registerPreferenceCookieDomain(baseDomain: string | null | undefined): void {
  if (!browser) return;

  const domain = resolveCookieDomain(baseDomain);
  if (domain === preferenceCookieDomain) return;
  preferenceCookieDomain = domain;

  if (readDevicePreferences()) rewritePrefsCookie(false);
  syncLanguageCookie(preferredLanguage.current);
}

/**
 * A rejected write leaves the cookie ahead of the backend, so the next load reverts to the stored
 * value; unreported, that surfaces as the preference undoing itself.
 */
function writeThroughReporting(prefs: UserDisplayPreferences): void {
  try {
    void Promise.resolve(writeThrough?.(prefs))
      .then((saved) => {
        if (isRecord(saved) && isRecord(saved.preferences))
          hydrateResolvedEnergyUnit(saved.preferences);
      })
      .catch((error: unknown) => {
        console.error("Failed to save display preferences:", error);
      });
  } catch (error) {
    console.error("Failed to save display preferences:", error);
  }
}

export const PREFERENCES_WRITE_THROUGH_DELAY_MS = 400;

let persistTimer: ReturnType<typeof setTimeout> | null = null;

/** Mirror to cookie immediately and debounce the backend write-through. */
function schedulePersist(): void {
  if (!browser) return;
  const prefs = collectPreferences();
  writePrefsCookie(prefs);
  if (persistTimer) clearTimeout(persistTimer);
  persistTimer = setTimeout(() => {
    persistTimer = null;
    writeThroughReporting(prefs);
  }, PREFERENCES_WRITE_THROUGH_DELAY_MS);
}

/**
 * Narrows a stored or server-sent value to a preference's type, or `undefined` when it is absent or
 * malformed. localStorage, the cookie and the storage event hold whatever some build of the app
 * last wrote there.
 */
type PrefParser<T> = (raw: unknown) => T | undefined;

const booleanPref: PrefParser<boolean> = (raw) => (typeof raw === "boolean" ? raw : undefined);

const numberPref: PrefParser<number> = (raw) =>
  typeof raw === "number" && Number.isFinite(raw) ? raw : undefined;

const stringPref: PrefParser<string> = (raw) => (typeof raw === "string" ? raw : undefined);

function oneOfPref<T extends string>(values: readonly T[]): PrefParser<T> {
  return (raw) => (isOneOf(values, raw) ? raw : undefined);
}

const widgetListPref: PrefParser<WidgetId[]> = (raw) =>
  Array.isArray(raw) ? raw.flatMap((id) => enumValue(WidgetId, id) ?? []) : undefined;

function parseJson(json: string): unknown {
  try {
    return JSON.parse(json);
  } catch {
    return undefined;
  }
}

function readInitial<T>(key: string, parse: PrefParser<T>): T | undefined {
  if (!browser) return undefined;
  const raw = localStorage.getItem(key);
  if (raw === null) return undefined;
  return parse(parseJson(raw));
}

function persistLocal<T>(key: string, value: T): void {
  if (!browser) return;
  try {
    localStorage.setItem(key, JSON.stringify(value));
  } catch {
    // Ignore quota / disabled-storage errors — the cookie + backend remain sources of truth.
  }
}

/**
 * A per-user preference with the same reactive `.current` surface as runed's PersistedState, so no
 * consumer changes. Writes propagate to localStorage (cache), the device cookies (see
 * {@link writePrefsCookie}), and the backend. `hydrate` sets the value without a backend/cookie echo
 * (used when applying server- or cross-tab-sourced values). `read` locates this preference inside a
 * `UserDisplayPreferences` payload, and is the single mapping used for both hydration and
 * server-side resolution.
 */
class SyncedPref<T> implements SyncedEntry {
  private _value: T;
  /** Whether this device holds a value of its own, as opposed to showing the default. */
  private _held: boolean;
  /** The tenant's presentation, shown in place of the default while this device stores no value. */
  private _fallback: T | undefined = $state(undefined);
  private _key: string;
  private _initial: T;
  private _select: (prefs: UserDisplayPreferences) => unknown;
  private _parse: PrefParser<T>;

  constructor(
    key: string,
    initial: T,
    select: (prefs: UserDisplayPreferences) => unknown,
    parse: PrefParser<T>
  ) {
    this._key = key;
    this._initial = initial;
    this._select = select;
    this._parse = parse;
    const stored = readInitial(key, parse);
    this._held = stored !== undefined;
    this._value = $state(stored ?? initial);
    syncedRegistry.set(key, this);
  }

  private _read(prefs: UserDisplayPreferences): T | undefined {
    return this._parse(this._select(prefs));
  }

  get current(): T {
    if (!browser) {
      for (const prefs of requestPreferences()?.layers ?? []) {
        const value = this._read(prefs);
        if (value !== undefined && value !== null) return value;
      }
    }
    return this._fallback ?? this._value;
  }

  /** The value one request's preference layers give it, highest precedence first, else the default. */
  resolve(layers: readonly UserDisplayPreferences[]): T {
    for (const prefs of layers) {
      const value = this._read(prefs);
      if (value !== undefined && value !== null) return value;
    }
    return this._initial;
  }

  /** What this device holds for the preference: never the default, never a fallback. */
  get stored(): T | undefined {
    return this._held ? this._value : undefined;
  }

  set current(value: T) {
    this._value = value;
    this._held = true;
    this._fallback = undefined;
    persistLocal(this._key, value);
    schedulePersist();
  }

  /**
   * Apply an externally-sourced value (server/cross-tab) without re-persisting outward. INVARIANT:
   * browser-only. Callers (reconcilePreferences, module-load cookie hydration, the storage
   * listener) are all `if (browser)`-gated; never call this during SSR — the `$state` is shared
   * across requests and would leak one user's value into another's render.
   */
  hydrate(value: T): void {
    this._value = value;
    this._held = true;
    this._fallback = undefined;
    persistLocal(this._key, value);
  }

  /**
   * Show a value this device has no stored choice for, without storing it: a default the viewer
   * inherits, which their own later choice replaces. Browser-only, like {@link hydrate}.
   */
  showDefault(value: T): void {
    if (localStorage.getItem(this._key) === null) this._value = value;
  }

  /** Hydrate from a preference payload, leaving the current value alone when unset. */
  hydrateFrom(prefs: UserDisplayPreferences): void {
    const value = this._read(prefs);
    if (value !== undefined && value !== null) this.hydrate(value);
  }

  /**
   * Show a payload's value in place of the hard-coded default while this device holds no value of
   * its own. It is kept apart from the stored value, so nothing persists it. Browser-only, as
   * {@link hydrate}.
   */
  fallBackTo(prefs: UserDisplayPreferences): void {
    if (this._held) return;
    this._fallback = this._read(prefs) ?? undefined;
  }

  /**
   * Show a payload's value, or the default where it has none, over whatever this device holds,
   * without storing it. Browser-only, as {@link hydrate}.
   */
  presentFrom(prefs: UserDisplayPreferences): void {
    this._value = this._read(prefs) ?? this._initial;
    this._held = false;
    this._fallback = undefined;
  }

  /** Drop what this device holds and show the default. Browser-only, as {@link hydrate}. */
  forget(): void {
    this._value = this._initial;
    this._held = false;
    this._fallback = undefined;
    localStorage.removeItem(this._key);
  }

  /** Hydrate from another tab's localStorage write, ignoring a malformed one. */
  hydrateJson(json: string): void {
    const value = this._parse(parseJson(json));
    if (value !== undefined) this.hydrate(value);
  }
}

// ==========================================
// Persisted State Instances
// ==========================================

/** Color theme preference (Nocturne vs Trio) Controls the CSS class applied to the document root */
export const colorTheme = new SyncedPref<ColorTheme>(
  "nocturne-color-theme",
  "nocturne",
  (p) => p.colorTheme,
  oneOfPref<ColorTheme>(Object.values(ColorThemePreference))
);

export const glucoseRangePalette = new SyncedPref<GlucoseRangePalette>(
  "nocturne-glucose-range-palette",
  "theme",
  (p) => p.glucoseRangePalette,
  oneOfPref<GlucoseRangePalette>(Object.values(GlucoseRangePalettePreference))
);

/**
 * Blood glucose units preference. The saved value follows the user across devices and tenants; this
 * device's value stays on one tenant's host (see {@link UNITS_COOKIE_NAME}).
 */
export const glucoseUnits = new SyncedPref<GlucoseUnits>(
  "nocturne-glucose-units",
  "mg/dl",
  (p) => p.glucoseUnits,
  oneOfPref<GlucoseUnits>(Object.values(GlucoseUnitsPreference))
);

/**
 * The food energy unit the user chose, or `null` to follow the backend's resolution from their
 * region format (see {@link getEnergyUnit}).
 */
export const energyUnit = new SyncedPref<EnergyUnit | null>(
  "nocturne-energy-unit",
  null,
  (p) => p.energyUnit,
  oneOfPref<EnergyUnit>(Object.values(EnergyUnitPreference))
);

// @wc-ignore
export const a1cName = new SyncedPref<A1cName>(
  "nocturne-a1c-name",
  "HbA1c",
  (p) => p.a1cName,
  oneOfPref<A1cName>(Object.values(A1cNamePreference))
);
// @wc-ignore
export const a1cUnits = new SyncedPref<A1cUnits>(
  "nocturne-a1c-units",
  "percent",
  (p) => p.a1cUnits,
  oneOfPref<A1cUnits>(Object.values(A1cUnitsPreference))
);

/** Time format preference (12-hour or 24-hour) */
export const timeFormat = new SyncedPref<TimeFormat>(
  "nocturne-time-format",
  "12",
  (p) => p.timeFormat,
  oneOfPref<TimeFormat>(Object.values(TimeFormatPreference))
);

// @wc-ignore
export const carbRatioFormat = new SyncedPref<CarbRatioFormat>(
  "nocturne-carb-ratio-format",
  "1:x",
  (p) => p.carbRatioFormat,
  oneOfPref<CarbRatioFormat>(Object.values(CarbRatioFormatPreference))
);

/**
 * Regional format preference. Empty (the default) means "follow the display language", which is
 * what a user who never opens this setting gets. Set it to e.g. "en-GB" or "de-DE" for European
 * date ordering and Monday-first calendars while keeping the interface in another language.
 */
export const regionFormat = new SyncedPref<RegionFormat>(
  "nocturne-region-format",
  "",
  (p) => p.regionFormat,
  oneOfPref<RegionFormat>(Object.values(RegionFormatPreference))
);

/** Night mode schedule toggle When enabled, automatically switches to dark mode at night */
export const nightModeSchedule = new SyncedPref<boolean>(
  "nocturne-night-mode-schedule",
  false,
  (p) => p.nightModeSchedule,
  booleanPref
);

/** Print each calendar day's in-range percentage over its time-in-range bar. */
export const calendarShowTirPercent = new SyncedPref<boolean>(
  "nocturne-calendar-show-tir-percent",
  false,
  (p) => p.calendarShowTirPercent,
  booleanPref
);

export const yearOverviewColors = new SyncedPref<
  NonNullable<UserDisplayPreferences["yearOverviewColors"]>
>(
  "nocturne-year-overview-colors",
  {},
  (p) => p.yearOverviewColors,
  (raw) => (isRecord(raw) ? raw : undefined)
);

/**
 * Dashboard top widgets configuration Stores the ordered list of widget IDs displayed in the top
 * widget grid
 */
export const dashboardTopWidgets = new SyncedPref<WidgetId[]>(
  "nocturne-dashboard-top-widgets",
  DEFAULT_TOP_WIDGETS,
  (p) => p.dashboardTopWidgets,
  widgetListPref
);

/**
 * How the user arranged the dashboard status rail; an empty object is the default rail (see
 * `effectiveRail`).
 */
export const dashboardRail = new SyncedPref<DashboardRailPreference>(
  "nocturne-dashboard-rail",
  {},
  (p) => p.dashboardRail,
  parseRailPreference
);

const LEGACY_CONSUMABLE_KINDS: readonly LegacyConsumableKind[] =
  Object.values(LegacyConsumableKind);

const legacyKindListPref: PrefParser<LegacyConsumableKind[]> = (raw) =>
  Array.isArray(raw) ? LEGACY_CONSUMABLE_KINDS.filter((kind) => raw.includes(kind)) : undefined;

/** The legacy ages the user hid from the rail's tracker pills. */
export const hiddenLegacyFallbacks = new SyncedPref<LegacyConsumableKind[]>(
  "nocturne-hidden-legacy-fallbacks",
  [],
  (p) => p.hiddenLegacyFallbacks,
  legacyKindListPref
);

// ==========================================
// Color Theme Management (Nocturne/Trio)
// ==========================================

/** The class each colour theme puts on the document root; the default theme puts none. */
export const THEME_ROOT_CLASS: Record<ColorTheme, string | null> = {
  nocturne: null,
  trio: "trio-theme",
  aaps: "aaps-theme",
  classic: "classic-theme",
  nightscout: "nightscout-theme",
};

/**
 * The themes that are dark whatever the colour scheme, because their stylesheet has no light block.
 * They carry no `.dark` class when the stored scheme is light, so a reader of the page's surface
 * has to ask this set. `dark-only-themes.test.ts` pins it to the theme stylesheets.
 */
export const DARK_ONLY_COLOR_THEMES: readonly ColorTheme[] = ["nightscout"];

/**
 * Apply color theme class to document. A class already right is left alone, so hydrating over
 * server-rendered markup changes nothing.
 */
function applyColorTheme(theme: ColorTheme): void {
  if (!browser) return;

  const root = document.documentElement;
  for (const [name, className] of Object.entries(THEME_ROOT_CLASS)) {
    if (className) root.classList.toggle(className, name === theme);
  }
}

export const RANGE_PALETTE_CLASS = "range-palette-clarity";

function applyGlucoseRangePalette(palette: GlucoseRangePalette): void {
  if (!browser) return;
  document.documentElement.classList.toggle(RANGE_PALETTE_CLASS, palette === "clarity");
}

/** Set glucose range palette and apply immediately */
export function setGlucoseRangePalette(palette: GlucoseRangePalette): void {
  if (glucoseRangePalette.current === palette) return;
  glucoseRangePalette.current = palette;
  applyGlucoseRangePalette(palette);
}

/** Set color theme and apply immediately */
export function setColorTheme(theme: ColorTheme): void {
  if (colorTheme.current === theme) return;
  colorTheme.current = theme;
  applyColorTheme(theme);
}

/** Get current color theme */
export function getColorTheme(): ColorTheme {
  return colorTheme.current;
}

/** Put the current theme's and range palette's classes on the document root. */
function applyRootClasses(): void {
  applyColorTheme(colorTheme.current);
  applyGlucoseRangePalette(glucoseRangePalette.current);
}

// ==========================================
// Color Scheme Management (Light/Dark/System)
// ==========================================

/**
 * Apply color scheme change using mode-watcher This provides instant visual feedback without page
 * reload
 */
export function setColorScheme(value: ColorScheme): void {
  setMode(value);
  rewritePrefsCookie(false);
}

/** Get the current user-preferred mode from mode-watcher Returns "system", "light", or "dark" */
export function getColorScheme(): ColorScheme {
  return userPrefersMode.current ?? "system";
}

/**
 * Re-export mode-watcher's reactive mode store This represents the actual current mode ("light" or
 * "dark"), resolved from system preference when set to "system"
 */
export { mode, userPrefersMode };

// ==========================================
// Glucose Units Helpers
// ==========================================

/** Get current glucose units */
export function getGlucoseUnits(): GlucoseUnits {
  return glucoseUnits.current;
}

/** Set glucose units */
export function setGlucoseUnits(units: GlucoseUnits): void {
  glucoseUnits.current = units;
}

// ==========================================
// Energy Unit Helpers
// ==========================================

const energyUnitPref = oneOfPref<EnergyUnit>(Object.values(EnergyUnitPreference));

/**
 * The backend's `effectiveEnergyUnit`. It is an answer rather than a preference, so it is never
 * written back, and it is refreshed from each save so a region change takes effect.
 */
let resolvedEnergyUnit = $state<EnergyUnit>("kcal");

function hydrateResolvedEnergyUnit(prefs: { effectiveEnergyUnit?: unknown }): void {
  if (!browser) return;
  const unit = energyUnitPref(prefs.effectiveEnergyUnit);
  if (unit) resolvedEnergyUnit = unit;
}

/** The unit food energy is shown and entered in. */
export function getEnergyUnit(): EnergyUnit {
  const chosen = energyUnit.current;
  if (chosen) return chosen;
  if (!browser) {
    for (const prefs of requestPreferences()?.layers ?? []) {
      const unit = energyUnitPref(prefs.effectiveEnergyUnit);
      if (unit) return unit;
    }
  }
  return resolvedEnergyUnit;
}

// ==========================================
// Prediction Settings
// ==========================================

/** Prediction time horizon in minutes Controls how far into the future predictions are shown */
export const predictionMinutes = new SyncedPref<number>(
  "nocturne-prediction-minutes",
  DEFAULT_PREDICTION_MINUTES,
  (p) => p.prediction?.minutes,
  numberPref
);

/** Prediction enabled state Controls whether prediction lines are shown on charts */
export const predictionEnabled = new SyncedPref<boolean>(
  "nocturne-prediction-enabled",
  true,
  (p) => p.prediction?.enabled,
  booleanPref
);

/** Get current prediction minutes */
export function getPredictionMinutes(): number {
  return predictionMinutes.current;
}

/** Get current prediction enabled state */
export function getPredictionEnabled(): boolean {
  return predictionEnabled.current;
}

/** Set prediction minutes */
export function setPredictionMinutes(minutes: number): void {
  predictionMinutes.current = minutes;
}

/** Set prediction enabled state */
export function setPredictionEnabled(enabled: boolean): void {
  predictionEnabled.current = enabled;
}

// ==========================================
// Prediction Display Mode
// ==========================================

export type PredictionDisplayMode = `${PredictionDisplayModeName}`;
const PREDICTION_DISPLAY_MODES: readonly PredictionDisplayMode[] =
  Object.values(PredictionDisplayModeName);

export type LineColorMode = `${ChartColorMode}`;
const LINE_COLOR_MODES: readonly LineColorMode[] = Object.values(ChartColorMode);

export type AreaMode = `${ChartAreaMode}`;

/** Prediction display mode preference */
export const predictionDisplayMode = new SyncedPref<PredictionDisplayMode>(
  "nocturne-prediction-display-mode",
  DEFAULT_PREDICTION_DISPLAY_MODE,
  (p) => p.prediction?.displayMode,
  oneOfPref(PREDICTION_DISPLAY_MODES)
);

// ==========================================
// Chart Lookback Settings
// ==========================================

export type TimeRangeOption = "2" | "4" | "6" | "12" | "24" | "48";

/**
 * Glucose chart lookback hours preference (display window width) This controls the span of time
 * shown, always ending at "now" Can be a preset value or a custom number from brush selection
 */
export const glucoseChartLookback = new SyncedPref<number>(
  "nocturne-glucose-chart-lookback",
  12,
  (p) => p.chart?.lookback,
  numberPref
);

/**
 * Default fetch range in hours for glucose chart data Always fetches this much data regardless of
 * display range
 */
export const GLUCOSE_CHART_FETCH_HOURS = 48;

// ==========================================
// Glucose Chart Visual Style
// ==========================================

export const chartLineColorMode = new SyncedPref<LineColorMode>(
  "nocturne-chart-line-color-mode",
  DEFAULT_CHART_COLOR_MODE,
  (p) => p.chart?.lineColorMode,
  oneOfPref(LINE_COLOR_MODES)
);

export const chartLineColor = new SyncedPref<string>(
  "nocturne-chart-line-color",
  DEFAULT_CHART_LINE_COLOR,
  (p) => p.chart?.lineColor,
  stringPref
);

export const chartPointColorMode = new SyncedPref<LineColorMode>(
  "nocturne-chart-point-color-mode",
  DEFAULT_CHART_COLOR_MODE,
  (p) => p.chart?.pointColorMode,
  oneOfPref(LINE_COLOR_MODES)
);

export const chartPointColor = new SyncedPref<string>(
  "nocturne-chart-point-color",
  DEFAULT_CHART_LINE_COLOR,
  (p) => p.chart?.pointColor,
  stringPref
);

export const chartShowPoints = new SyncedPref<boolean>(
  "nocturne-chart-show-points",
  true,
  (p) => p.chart?.showPoints,
  booleanPref
);

export const chartAreaMode = new SyncedPref<AreaMode>(
  "nocturne-chart-area-mode",
  ChartAreaMode.Off,
  (p) => p.chart?.areaMode,
  oneOfPref<AreaMode>(Object.values(ChartAreaMode))
);

export const chartAreaOpacity = new SyncedPref<number>(
  "nocturne-chart-area-opacity",
  0.5,
  (p) => p.chart?.areaOpacity,
  numberPref
);

/**
 * Always render chart range/category patterns on screen, not just in print. An accessibility aid
 * for colour-blind and low-vision users — textures distinguish series that otherwise rely on colour
 * alone.
 */
export const chartAlwaysShowPatterns = new SyncedPref<boolean>(
  "nocturne-chart-always-show-patterns",
  false,
  (p) => p.chart?.alwaysShowPatterns,
  booleanPref
);

// ==========================================
// Collect / apply the synced preference set
// ==========================================

/**
 * Assemble the per-user preference payload from what this device holds, leaving out any field still
 * on its default or showing the tenant's presentation. Shape mirrors the backend
 * `UserDisplayPreferences` (nested prediction/chart).
 */
export function collectPreferences(): UserDisplayPreferences {
  return {
    yearOverviewColors: yearOverviewColors.stored,
    glucoseUnits: glucoseUnits.stored,
    a1cName: a1cName.stored,
    a1cUnits: a1cUnits.stored,
    carbRatioFormat: carbRatioFormat.stored,
    timeFormat: timeFormat.stored,
    regionFormat: regionFormat.stored,
    energyUnit: energyUnit.stored ?? undefined,
    colorTheme: colorTheme.stored,
    glucoseRangePalette: glucoseRangePalette.stored,
    nightModeSchedule: nightModeSchedule.stored,
    calendarShowTirPercent: calendarShowTirPercent.stored,
    dashboardTopWidgets: dashboardTopWidgets.stored,
    dashboardRail: dashboardRail.stored,
    hiddenLegacyFallbacks: hiddenLegacyFallbacks.stored,
    prediction: {
      enabled: predictionEnabled.stored,
      minutes: predictionMinutes.stored,
      displayMode: predictionDisplayMode.stored,
    },
    chart: {
      lineColorMode: chartLineColorMode.stored,
      lineColor: chartLineColor.stored,
      pointColorMode: chartPointColorMode.stored,
      pointColor: chartPointColor.stored,
      showPoints: chartShowPoints.stored,
      areaMode: chartAreaMode.stored,
      areaOpacity: chartAreaOpacity.stored,
      alwaysShowPatterns: chartAlwaysShowPatterns.stored,
      lookback: glucoseChartLookback.stored,
    },
  };
}

function hydratePreferences(prefs: UserDisplayPreferences): void {
  for (const pref of syncedRegistry.values()) pref.hydrateFrom(prefs);
  hydrateResolvedEnergyUnit(prefs);
}

/**
 * Apply a server- (or cookie-) sourced preference payload to the store without echoing back to the
 * backend. Only fields present in `prefs` are applied. Optionally refreshes the cookie mirror so it
 * matches the applied state.
 */
export function applyPreferences(
  prefs: UserDisplayPreferences | null | undefined,
  options: { refreshCookie?: boolean } = {}
): void {
  if (!prefs) return;

  hydratePreferences(prefs);

  applyRootClasses();
  if (options.refreshCookie) writePrefsCookie(collectPreferences());
}

/**
 * Draw a guest with the tenant's presentation wherever the guest has set nothing themselves. The
 * values are shown, not stored, so the tenant's never become the guest's own and a later change of
 * the owner's reaches them.
 */
export function applyTenantPresentation(prefs: UserDisplayPreferences | null | undefined): void {
  if (!browser) return;

  // An empty presentation clears the fallbacks, so a guest who signs in on this tab stops seeing
  // the tenant's values.
  if (prefs) hydrateResolvedEnergyUnit(prefs);
  for (const pref of syncedRegistry.values()) pref.fallBackTo(prefs ?? {});
  applyRootClasses();
}

/**
 * True when a server preference payload carries at least one saved value. `effectiveEnergyUnit` is
 * resolved on every response, saved or not.
 */
export function hasStoredPreferences(prefs: UserDisplayPreferences | null | undefined): boolean {
  if (!prefs) return false;
  return Object.entries(prefs).some(
    ([key, v]) => key !== "effectiveEnergyUnit" && v !== undefined && v !== null
  );
}

/** Ensures reconciliation happens once per document load, not on every client navigation. */
let preferencesReconciled = false;

/**
 * Reconcile the store against the authenticated user's server preferences on load.
 *
 * - server has values -> apply them (server wins across devices)
 * - server empty AND this device has customizations -> seed the backend from them once Generalizes
 *   the language reconciliation previously inlined in +layout.ts.
 *
 * Runs at most once per document load: `+layout.ts`'s universal `load` re-runs on every client
 * navigation, but `data.user` is derived only from `locals` (no url/params dependency), so it stays
 * frozen at the initial snapshot. Re-applying it on each navigation would revert a preference the
 * user just changed in-session, so we guard with `preferencesReconciled`.
 */
export function reconcilePreferences(serverPrefs: UserDisplayPreferences | null | undefined): void {
  if (!browser || preferencesReconciled) return;
  preferencesReconciled = true;
  if (serverPrefs) hydrateResolvedEnergyUnit(serverPrefs);

  if (hasStoredPreferences(serverPrefs)) {
    applyPreferences(serverPrefs, { refreshCookie: true });
  } else if (hasAnyLocalPreference()) {
    // No server blob yet, but this device carries customizations (existing user or a device
    // that already synced): seed the backend from them once. Gated on local customization so an
    // uncustomized device never seeds all-defaults over another device's real preferences.
    const prefs = collectPreferences();
    writePrefsCookie(prefs);
    writeThroughReporting(prefs);
  }
}

/**
 * Shows the tenant's default glucose units to a member with no units stored anywhere: not on the
 * server (reconciled first) and not on this device. Nothing is written, so the default is never
 * mistaken for the member's own choice and seeded back as one.
 */
export function showTenantDefaultUnits(units: string | null | undefined): void {
  if (!browser) return;
  const parsed = oneOfPref<GlucoseUnits>(Object.values(GlucoseUnitsPreference))(units);
  if (parsed) glucoseUnits.showDefault(parsed);
}

/**
 * Draw a share as its owner draws it: the owner's presentation, and the default for every field the
 * owner left unset, never the viewer's own preferences, which the base-domain cookie still carries
 * onto the share host. Nothing is stored, so the owner's values never become the viewer's. Once per
 * document load, as {@link reconcilePreferences}, so a change the viewer makes in-session is not
 * reverted on navigation.
 */
export function presentOwnerPreferences(prefs: UserDisplayPreferences | null | undefined): void {
  if (!browser || preferencesReconciled) return;
  preferencesReconciled = true;

  if (prefs) hydrateResolvedEnergyUnit(prefs);
  for (const pref of syncedRegistry.values()) pref.presentFrom(prefs ?? {});
  applyRootClasses();
}

/**
 * True if any synced preference has a stored value on this device (legacy localStorage / prior
 * sync).
 */
function hasAnyLocalPreference(): boolean {
  if (!browser) return false;
  for (const key of syncedRegistry.keys()) {
    if (localStorage.getItem(key) !== null) return true;
  }
  return false;
}

// ==========================================
// Preference cookie helpers
// ==========================================

/**
 * The `document.cookie` assignments storing one preference cookie, in the order they must be made.
 * Pure so the scoping rules are testable without a DOM.
 *
 * A browser that stored the cookie before it was widened presents both variants under one `Cookie`
 * header with no way to tell them apart, so a widened write expires the host-scoped one first.
 * Unwidened there is only one cookie, and that expiry would delete the value being written.
 */
export function preferenceCookieWrites(
  name: string,
  value: string,
  maxAge: number,
  domain: string | null
): string[] {
  const write = `${name}=${value};path=/;max-age=${maxAge};SameSite=Lax`;
  if (!domain) return [write];

  return [`${name}=;path=/;max-age=0;SameSite=Lax`, `${write};domain=${domain}`];
}

/**
 * The one writer for every preference cookie; each caller names the cookie's scope. It writes none
 * on the wrapped host, which sets no cookie.
 */
function writePreferenceCookie(
  name: string,
  value: string,
  maxAge: number,
  domain: string | null
): void {
  if (!browser || isWrappedHostDocument()) return;
  for (const assignment of preferenceCookieWrites(name, value, maxAge, domain)) {
    document.cookie = assignment;
  }
}

/**
 * The scheme rides in the prefs cookie beside the synced preferences but is not one of them:
 * mode-watcher owns it, and it is never sent to the backend, so the server can read it from the
 * first request and render the right theme.
 */
const COLOR_SCHEME_COOKIE_KEY = "colorScheme";

/**
 * The fields of the current `nocturne-prefs` cookie the store has no preference for, at the top
 * level and inside `prediction` and `chart`: written by a newer build, and not the store's to drop.
 * The store's own shape is what {@link collectPreferences} returns, so a field added there is known
 * without a second list.
 */
function unknownCookieFields(): {
  top: Record<string, unknown>;
  prediction: object;
  chart: object;
} {
  const cookie = parsePrefsCookie(readCookie(PREFS_COOKIE_NAME));
  const shape = collectPreferences();
  const unknownIn = (
    source: object | null | undefined,
    known: object,
    skip?: string
  ): Record<string, unknown> => {
    const fields: Record<string, unknown> = {};
    if (!isRecord(source)) return fields;
    for (const key of Object.keys(source)) {
      if (!(key in known) && key !== skip) fields[key] = Reflect.get(source, key);
    }
    return fields;
  };
  return {
    top: unknownIn(cookie, shape, COLOR_SCHEME_COOKIE_KEY),
    prediction: unknownIn(cookie?.prediction, shape.prediction ?? {}),
    chart: unknownIn(cookie?.chart, shape.chart ?? {}),
  };
}

/**
 * Mirror a preference set into this device's cookies: units into the host-only
 * {@link UNITS_COOKIE_NAME}, everything else into `nocturne-prefs` on the base domain. A known field
 * takes the payload's value, absent when the payload has none; a field the cookie holds that the
 * store has no preference for, nested ones included, is carried over.
 */
function writePrefsCookie(prefs: UserDisplayPreferences): void {
  const { glucoseUnits: units, ...shared } = prefs;
  const carried = unknownCookieFields();
  const written: Record<string, unknown> = { ...carried.top, ...shared };
  for (const key of ["prediction", "chart"] as const) {
    const nested = { ...carried[key], ...definedFields(shared[key]) };
    if (Object.keys(nested).length > 0) written[key] = nested;
  }
  written[COLOR_SCHEME_COOKIE_KEY] = getColorScheme();
  writePreferenceCookie(
    PREFS_COOKIE_NAME,
    encodeURIComponent(JSON.stringify(written)),
    PREFS_COOKIE_MAX_AGE,
    preferenceCookieDomain
  );
  writePreferenceCookie(UNITS_COOKIE_NAME, units ?? "", units ? PREFS_COOKIE_MAX_AGE : 0, null);
}

/** Decode a raw `nocturne-prefs` cookie value. */
export function parsePrefsCookie(value: string | null | undefined): UserDisplayPreferences | null {
  if (!value) return null;
  try {
    const parsed: unknown = JSON.parse(decodeURIComponent(value));
    // Fields are left unchecked here: each SyncedPref parses its own on hydration.
    return isRecord(parsed) ? parsed : null;
  } catch {
    return null;
  }
}

/**
 * This device's display preferences from its raw `nocturne-prefs` and units cookie values; also
 * used server-side, so SSR reads the device as the browser does. Units come only from the units
 * cookie: one that `nocturne-prefs` still carries names no tenant, so it is ignored.
 */
export function parseDevicePreferences(
  prefsCookie: string | null | undefined,
  unitsCookie: string | null | undefined
): UserDisplayPreferences | null {
  const prefs = parsePrefsCookie(prefsCookie);
  const glucoseUnits = oneOfPref<GlucoseUnits>(Object.values(GlucoseUnitsPreference))(unitsCookie);
  if (!prefs && !glucoseUnits) return null;
  return { ...prefs, glucoseUnits };
}

/**
 * The value of a named cookie in a `document.cookie` header, taking the LAST of same-name rows.
 *
 * Through the widening transition a browser can hold both a host-scoped and a base-domain variant,
 * indistinguishable in the header. RFC 6265 orders equal-path cookies oldest first, so the last is
 * the newer of the two — taking the first would let a stale value win and then be written back as
 * the widened one.
 */
export function readCookieFrom(header: string, name: string): string | null {
  const match = header.split("; ").findLast((row) => row.startsWith(`${name}=`));
  return match ? match.slice(name.length + 1) : null;
}

/** The scheme stored in a raw `nocturne-prefs` cookie value, or `null` when absent or unreadable. */
export function parseColorSchemeCookie(value: string | null | undefined): ColorScheme | null {
  const prefs = parsePrefsCookie(value);
  const raw = isRecord(prefs) ? prefs[COLOR_SCHEME_COOKIE_KEY] : undefined;
  return COLOR_SCHEMES.find((scheme) => scheme === raw) ?? null;
}

function definedFields(value: object | null | undefined): Record<string, unknown> {
  const fields: Record<string, unknown> = {};
  if (!value) return fields;
  for (const key of Object.keys(value)) {
    const field: unknown = Reflect.get(value, key);
    if (field !== undefined) fields[key] = field;
  }
  return fields;
}

function overlayNested<T extends object>(base: T | undefined, over: T | undefined): T | undefined {
  const nested = Object.assign({}, base, definedFields(over));
  return Object.keys(nested).length > 0 ? nested : undefined;
}

/**
 * `over`'s defined fields laid over `base`. `prediction` and `chart` merge field by field, so a key
 * of either that only `base` holds survives.
 */
function overlayPreferences(
  base: UserDisplayPreferences,
  over: UserDisplayPreferences
): UserDisplayPreferences {
  return {
    ...base,
    ...definedFields(over),
    prediction: overlayNested(base.prediction, over.prediction),
    chart: overlayNested(base.chart, over.chart),
  };
}

/**
 * Rewrites the cookie from its own fields. With `fillFromHeld` the fields this device holds
 * (localStorage, never a default) are laid over them too: a device whose cookie predates a field
 * then renders it on the server as well. Hydration has already applied every cookie field the store
 * can read, so a device value differs from the cookie's only where the cookie lacks the field or
 * holds it unreadably, and there the device's wins. Units stay as the units cookie has them. Call
 * after the cookie has been hydrated.
 */
function rewritePrefsCookie(fillFromHeld: boolean): void {
  const device = readDevicePreferences() ?? {};
  const rewritten = fillFromHeld ? overlayPreferences(device, collectPreferences()) : device;
  writePrefsCookie({ ...rewritten, glucoseUnits: device.glucoseUnits });
}

function readCookie(name: string): string | null {
  return browser ? readCookieFrom(document.cookie, name) : null;
}

function readDevicePreferences(): UserDisplayPreferences | null {
  return parseDevicePreferences(readCookie(PREFS_COOKIE_NAME), readCookie(UNITS_COOKIE_NAME));
}

// Hydrate synchronously from the cookie on load (before first paint) so a known
// device renders the user's units/theme immediately; server reconciliation
// (via reconcilePreferences in +layout) then confirms/corrects.
if (browser) {
  const devicePreferences = readDevicePreferences();
  // localStorage can hold units another tenant's cookie put there, which SSR never sees.
  if (!devicePreferences?.glucoseUnits) glucoseUnits.forget();
  if (devicePreferences) hydratePreferences(devicePreferences);
  rewritePrefsCookie(true);

  // Cross-tab sync: mirror another tab's change into this tab's store.
  window.addEventListener("storage", (event) => {
    if (!event.key || event.newValue === null) return;
    const pref = syncedRegistry.get(event.key);
    if (!pref) return;
    pref.hydrateJson(event.newValue);
    if (event.key === "nocturne-color-theme") applyColorTheme(colorTheme.current);
    if (event.key === "nocturne-glucose-range-palette") {
      applyGlucoseRangePalette(glucoseRangePalette.current);
    }
  });
}

// ==========================================
// Language Preference
// ==========================================

/** Re-export supported locales for external use */
export { supportedLocales };

const DEFAULT_LANGUAGE: SupportedLocale = "en";

/**
 * Language preference - stored in localStorage and synced to cookie for SSR. Kept out of the
 * display-preferences blob because server-side locale resolution reads its own cookie + subject
 * column; server-side reads therefore take the request context's language slot rather than a
 * `UserDisplayPreferences` field.
 */
class LanguagePref {
  private _persisted = new PersistedState<SupportedLocale>("nocturne-language", DEFAULT_LANGUAGE);

  get current(): SupportedLocale {
    if (!browser) return requestPreferences()?.language ?? DEFAULT_LANGUAGE;
    return this._persisted.current;
  }

  set current(locale: SupportedLocale) {
    this._persisted.current = locale;
  }
}

export const preferredLanguage = new LanguagePref();

/** Cookie name for language preference - used by SSR */
export const LANGUAGE_COOKIE_NAME = "nocturne-language";

const LANGUAGE_COOKIE_MAX_AGE = 31536000; // 1 year

/**
 * The language the browser will settle on, from the same sources in the same order: a saved subject
 * preference outranks the cookie that mirrors localStorage. SSR output only matches hydration while
 * this order matches the client's.
 */
export function resolveLanguage(...candidates: (string | null | undefined)[]): SupportedLocale {
  for (const candidate of candidates) {
    if (candidate && isSupportedLocale(candidate)) return candidate;
  }
  return DEFAULT_LANGUAGE;
}

/**
 * Check if user has explicitly set a language preference Returns true if the localStorage key
 * exists (user has chosen a language)
 */
export function hasLanguagePreference(): boolean {
  if (!browser) return false;
  return localStorage.getItem("nocturne-language") !== null;
}

/** Sync language preference to cookie for server-side access */
function syncLanguageCookie(locale: SupportedLocale): void {
  writePreferenceCookie(
    LANGUAGE_COOKIE_NAME,
    locale,
    LANGUAGE_COOKIE_MAX_AGE,
    preferenceCookieDomain
  );
}

/**
 * The language to start from, given what this origin stored and what the shared cookie carries.
 *
 * localStorage is per-origin while the cookie spans the base domain, so a first visit to a sibling
 * subdomain has no stored value and must adopt the cookie's. Writing the default back instead would
 * destroy the choice on every host, not merely fail to honour it on this one. A stored value is
 * this device's own answer and wins; an unrecognised cookie is ignored.
 */
export function resolveInitialLanguage(
  stored: string | null,
  cookie: string | null
): SupportedLocale | null {
  if (stored !== null) return null;
  return cookie && isSupportedLocale(cookie) ? cookie : null;
}

/**
 * Get display name for a language code using Intl.DisplayNames
 *
 * @param code The language code (e.g., "en", "fr")
 * @param displayIn The language to display the name in (defaults to "en")
 * @returns The display name (e.g., "French" or "Français")
 */
export function getLanguageLabel(code: SupportedLocale, displayIn: SupportedLocale = "en"): string {
  try {
    const displayNames = new Intl.DisplayNames([displayIn], { type: "language" });
    return displayNames.of(code) ?? code;
  } catch {
    return code;
  }
}

/** A date whose day, month and year are all unambiguous, so a sample shows the real ordering. */
const REGION_SAMPLE_DATE = new Date(2026, 11, 31);

/**
 * Label for a regional format: the region's name in the user's own language, then the date it
 * produces and the day its weeks start on. Both samples are spelled out because neither is
 * guessable from a country name — Portugal writes 31/12/2026 but still starts its weeks on Sunday —
 * and nobody picks a calendar style by its BCP-47 tag.
 */
export function regionFormatLabel(tag: RegionFormat): string {
  if (!tag) return "Match my language";

  const region = tag.split("-")[1];
  let name: string = tag;
  try {
    name = new Intl.DisplayNames([preferredLanguage.current], { type: "region" }).of(region) ?? tag;
  } catch {
    // Unknown region subtag: the tag itself is still a usable label.
  }

  const sample = REGION_SAMPLE_DATE.toLocaleDateString(tag);
  const weekStart = weekStartName(tag, preferredLanguage.current);
  return `${name}: ${sample}, weeks start ${weekStart}`;
}

/**
 * Get native language label (language name in its own language)
 *
 * @param code The language code
 * @returns The native label (e.g., "Français" for "fr")
 */
export function getNativeLanguageLabel(code: SupportedLocale): string {
  return getLanguageLabel(code, code);
}

/** Check if a locale is supported */
export function isSupportedLocale(locale: string): locale is SupportedLocale {
  return supportedLocales.some((supported) => supported === locale);
}

/**
 * Set language preference and sync to cookie Optionally updates the backend user preference via
 * remote function
 *
 * @param locale The locale to set
 * @param updateBackend Optional callback to update backend preference
 */
export async function setLanguage(
  locale: SupportedLocale,
  updateBackend?: (locale: string) => Promise<unknown>
): Promise<void> {
  if (!isSupportedLocale(locale)) {
    console.warn(`Unsupported locale: ${locale}`);
    return;
  }

  preferredLanguage.current = locale;
  syncLanguageCookie(locale);

  // Dynamically load the locale for wuchale. A failure propagates, as it does
  // from the +layout.ts loaders: swallowing it would leave the preference
  // switched with no catalog behind it, which renders every message as ''.
  if (browser) {
    const { loadLocale } = await import("wuchale/load-utils");
    await loadLocale(locale);
  }

  // Update backend preference if callback provided
  if (updateBackend) {
    try {
      await updateBackend(locale);
    } catch (error) {
      console.error("Failed to update backend language preference:", error);
    }
  }
}

/** Get current language preference */
export function getLanguage(): SupportedLocale {
  return preferredLanguage.current;
}

if (browser) {
  const adopted = resolveInitialLanguage(
    localStorage.getItem(LANGUAGE_COOKIE_NAME),
    readCookie(LANGUAGE_COOKIE_NAME)
  );
  if (adopted) preferredLanguage.current = adopted;

  syncLanguageCookie(preferredLanguage.current);
}
