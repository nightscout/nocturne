import type {
  BasalDeliveryOrigin,
  BolusType2,
  ChartColor,
  MissingTherapySetting,
  ChartSpanKind,
  DeviceEventType,
  LegacyConsumableKind,
  MealPeriod,
  StateSpanCategory,
  SystemEventCategory,
  SystemEventType,
  TrackerCategory,
} from "./enums.js";

/**
 * The API's `DashboardChartData` and its parts, as far as the chart reads them. The app's generated
 * types are assignable to these; a host without the generated client builds them.
 */
export interface ChartThresholdsDto {
  low?: number;
  high?: number;
  veryLow?: number;
  veryHigh?: number;
  targetLow?: number | undefined;
  targetHigh?: number | undefined;
}

export interface TimeSeriesPointDto {
  timestamp?: number;
  value?: number | null;
  /** On insulin on board: it holds an extended bolus as if all of it was given at its start. */
  extendedBolusCountedWhole?: boolean;
}

export interface BasalPointDto {
  timestamp?: number;
  /** Absent where no basal rate is known, which the chart draws as a gap. */
  rate?: number | undefined;
  scheduledRate?: number | undefined;
  /** The part of `rate` above `scheduledRate` that is an extended bolus, drawn in `fillColor`. */
  extendedBolusRate?: number | undefined;
  drawn?: CountedBolusDrawingDto | undefined;
  origin?: BasalDeliveryOrigin;
  fillColor?: ChartColor;
  strokeColor?: ChartColor;
}

/**
 * How basal delivery is drawn where a bolus of another source counts a part of it: each member in
 * place of the one of its name.
 */
export interface CountedBolusDrawingDto {
  rate?: number;
  extendedBolusRate?: number;
  origin?: BasalDeliveryOrigin;
  fillColor?: ChartColor;
  strokeColor?: ChartColor;
  countedByBolus?: CountedByBolusDto | undefined;
}

export interface CountedByBolusDto {
  treatmentId?: string;
  time?: number;
  insulin?: number;
}

export interface GlucosePointDto {
  time?: number;
  sgv?: number;
  direction?: string | undefined;
  dataSource?: string | undefined;
  startsRun?: boolean;
  outsideSensorRange?: string | undefined;
  unsmoothedBehindMgdl?: number | undefined;
}

export interface BolusMarkerDto {
  time?: number;
  insulin?: number;
  treatmentId?: string | undefined;
  /** The id of the record, which a click opens. */
  recordId?: string | undefined;
  bolusType?: BolusType2;
  isOverride?: boolean;
  dataSource?: string | undefined;
  /** The basal area shows when the extended part of this bolus was given. */
  extendedPartInBasal?: boolean;
}

export interface CarbMarkerDto {
  time?: number;
  carbs?: number;
  label?: string | undefined;
  mealPeriod?: MealPeriod | undefined;
  treatmentId?: string | undefined;
  /** The id of the record, which a click opens. */
  recordId?: string | undefined;
  isOffset?: boolean;
  dataSource?: string | undefined;
}

export interface DeviceEventMarkerDto {
  time?: number;
  eventType?: DeviceEventType;
  notes?: string | undefined;
  treatmentId?: string | undefined;
  /** The id of the record, which a click opens. */
  recordId?: string | undefined;
  color?: ChartColor;
  renewal?: LegacyConsumableKind | undefined;
  isInferred?: boolean;
}

export interface BasalInjectionMarkerDto {
  id?: string;
  time?: number;
  units?: number;
  insulinName?: string | undefined;
}

export interface BgCheckMarkerDto {
  time?: number;
  glucose?: number;
  glucoseType?: string | undefined;
  treatmentId?: string | undefined;
  recordId?: string | undefined;
}

export interface ChartNoteDto {
  id?: string;
  time?: number;
  text?: string;
  author?: string | undefined;
  standsAlone?: boolean;
}

export interface ProfileActivationDto {
  id?: string;
  baseProfileName?: string;
  displayName?: string;
  percentage?: number;
  timeshiftHours?: number;
  phase?: string;
  origin?: string;
  app?: string | undefined;
  dataSource?: string | undefined;
  notes?: string | undefined;
  enteredBy?: string | undefined;
  isTemporary?: boolean;
  startMills?: number;
  endMills?: number | undefined;
}

export interface ChartStateSpanDto {
  id?: string;
  kind?: ChartSpanKind;
  category?: StateSpanCategory | undefined;
  state?: string;
  startMills?: number;
  endMills?: number | undefined;
  color?: ChartColor;
  metadata?: { [key: string]: unknown } | undefined;
  profileActivation?: ProfileActivationDto | undefined;
}

export interface ChartTemporaryTargetDto {
  id?: string;
  startMills?: number;
  endMills?: number | undefined;
  low?: number;
  high?: number;
  reason?: string | undefined;
}

export interface BasalDeliverySpanDto {
  id?: string;
  startMills?: number;
  endMills?: number | undefined;
  rate?: number;
  origin?: BasalDeliveryOrigin;
  source?: string | undefined;
  fillColor?: ChartColor;
  strokeColor?: ChartColor;
  drawn?: CountedBolusDrawingDto | undefined;
}

export interface SystemEventMarkerDto {
  id?: string;
  time?: number;
  eventType?: SystemEventType;
  category?: SystemEventCategory;
  code?: string | undefined;
  description?: string | undefined;
  color?: ChartColor;
}

export interface TrackerMarkerDto {
  id?: string;
  definitionId?: string;
  name?: string;
  category?: TrackerCategory;
  time?: number;
  icon?: string | undefined;
  color?: ChartColor;
}

export interface FluidMarkerDto {
  time?: number;
  volumeMl?: number;
}

export interface DashboardChartDataDto {
  /** The read scopes of the categories the viewer's access left out. */
  withheldCategories?: string[];
  iobSeries?: TimeSeriesPointDto[];
  cobSeries?: TimeSeriesPointDto[];
  basalSeries?: BasalPointDto[];
  maxBasalRate: number;
  minIob: number;
  maxIob: number;
  maxCob: number;
  iobMissingSettings?: MissingTherapySetting[];
  cobMissingSettings?: MissingTherapySetting[];
  glucoseData?: GlucosePointDto[];
  glucoseGapLimitMinutes?: number;
  invalidGlucoseData?: GlucosePointDto[];
  thresholds?: ChartThresholdsDto;
  bolusMarkers?: BolusMarkerDto[];
  carbMarkers?: CarbMarkerDto[];
  deviceEventMarkers?: DeviceEventMarkerDto[];
  bgCheckMarkers?: BgCheckMarkerDto[];
  notes?: ChartNoteDto[];
  pumpModeSpans?: ChartStateSpanDto[];
  profileSpans?: ChartStateSpanDto[];
  overrideSpans?: ChartStateSpanDto[];
  temporaryTargetSpans?: ChartTemporaryTargetDto[];
  activitySpans?: ChartStateSpanDto[];
  dataExclusionSpans?: ChartStateSpanDto[];
  tempBasalSpans?: ChartStateSpanDto[];
  basalDeliverySpans?: BasalDeliverySpanDto[];
  lastPumpSyncMills?: number | undefined;
  basalInjectionMarkers?: BasalInjectionMarkerDto[];
  systemEventMarkers?: SystemEventMarkerDto[];
  trackerMarkers?: TrackerMarkerDto[];
  fluidMarkers?: FluidMarkerDto[];
}
