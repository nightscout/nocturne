// Lightweight glucose source for the anonymous public clock view (/clock/{id}).
//
// Unlike the authenticated RealtimeStore (which fetches many data types and holds an
// open realtime socket), this store only polls the capability-scoped, glucose-only
// endpoint keyed by the clock UUID. It exposes the same surface a clock face renders
// (ClockGlucoseSource) so ClockFaceRenderer works unchanged for logged-out viewers.

import {
  clockFaceAlertsClient,
  clockFaceDataClient,
  clockFacesClient,
} from "#lib/api/browser-clients.js";
import type {
  ClockAlertDto,
  ClockFaceConfig,
  ClockFaceData,
  ClockGlucoseDto,
} from "#lib/api/index.js";
import { chartReadFailed } from "#lib/components/dashboard/glucose-chart/engine/chart-read-error.svelte.js";
import { toPredictionData } from "#lib/api/prediction-data.js";
import {
  isFaceNotFound,
  MISSING_AFTER_MS,
  MISSING_POLL_INTERVAL_MS,
} from "./clock-face-not-found.js";
import { clockScreenId } from "./clock-screen-id.js";
import { readServerClock } from "./server-clock.svelte";
import { measuredMgdl } from "#lib/utils/shown-glucose.svelte.js";
import { untrack } from "svelte";
import {
  transformChartData,
  type PredictionData,
  type TransformedChartData,
} from "@nocturne/charts/core";
import {
  faceDrawsChart,
  faceReadsData,
  type ClockFaceDataSource,
} from "#lib/components/clock/clock-face-data.svelte.js";
import type { ClockGlucoseSource } from "./realtime-store.svelte";

/** Glucose only changes every ~5 min, so a 30s poll keeps a public clock current cheaply. */
const POLL_INTERVAL_MS = 30_000;

/**
 * Each page's own interval, up to 5 s either side of {@link POLL_INTERVAL_MS}. The API writes one
 * screen's heartbeat at a time, so screens that load together must drift apart.
 */
const ownPollInterval = () => POLL_INTERVAL_MS - 5_000 + Math.random() * 10_000;

/** An alarm should reach the room within seconds of firing. */
const ALERT_POLL_INTERVAL_MS = 10_000;

/** IOB, COB, basal and the forecast move with each reading or dose. */
const DATA_POLL_INTERVAL_MS = 60_000;

/** A chart window of hours gains one point per reading; the latest reading itself polls faster. */
const CHART_POLL_INTERVAL_MS = 5 * 60_000;

/**
 * How many polls in a row may fail before the values they last read are dropped. The values carry
 * no time of their own, so a clock that cannot reach the API would otherwise show an old dose or
 * forecast as current.
 */
const STALE_AFTER_FAILED_POLLS = 3;

export class PublicClockStore implements ClockGlucoseSource, ClockFaceDataSource {
  private readonly clockId: string;
  private readonly pollInterval = ownPollInterval();
  private pollTimer: ReturnType<typeof setInterval> | null = null;
  private alertTimer: ReturnType<typeof setInterval> | null = null;
  private dataTimer: ReturnType<typeof setInterval> | null = null;
  private chartTimer: ReturnType<typeof setInterval> | null = null;
  private failedDataPolls = 0;
  private failedChartPolls = 0;
  private notFoundSince: number | null = null;
  private alertsWanted = false;
  private faceConfig: ClockFaceConfig | null = null;

  /** What the face's other elements show, read by the face's id; null until the first read. */
  data = $state.raw<ClockFaceData | null>(null);
  chart = $state.raw<TransformedChartData | null>(null);
  predictions = $state.raw<PredictionData | null>(null);
  chartError = $state<string | null>(null);

  /** Alarms firing now, for a face that shows alerts; empty otherwise. */
  alerts = $state.raw<ClockAlertDto[]>([]);

  /** Most recent readings, newest first (the endpoint returns the latest one). */
  private readings = $state.raw<ClockGlucoseDto[]>([]);

  /** True once the first poll has completed (success or failure), to gate the loading UI. */
  loaded = $state(false);

  /**
   * True once the API has said for {@link MISSING_AFTER_MS} that the face does not exist. The store
   * then holds nothing, so a screen left open does not show the last answers as current, and asks
   * for the face each {@link MISSING_POLL_INTERVAL_MS}; it shows the face again if the face
   * answers.
   */
  missing = $state(false);

  constructor(clockId: string) {
    this.clockId = clockId;
  }

  currentBG = $derived(measuredMgdl(this.readings[0]?.mgdl));
  outsideSensorRange = $derived(this.readings[0]?.outsideSensorRange);
  direction = $derived(this.currentBG === null ? "" : (this.readings[0]?.direction ?? ""));
  lastUpdated = $derived(this.readings[0]?.mills ?? null);
  status = $derived(this.currentBG === null ? undefined : this.readings[0]?.status);
  demoMode = $derived(this.readings.some((r) => r.dataSource === "demo-service"));

  bgDelta = $derived(this.readings[0]?.delta ?? null);

  /** Begin polling. No-op during SSR. */
  async start(): Promise<void> {
    if (typeof window === "undefined") return;
    document.addEventListener("visibilitychange", this.onVisibilityChange);
    await this.poll();
    this.pollEvery(this.pollInterval);
  }

  private pollEvery(interval: number): void {
    if (this.pollTimer) clearInterval(this.pollTimer);
    this.pollTimer = setInterval(() => this.poll(), interval);
  }

  /**
   * The glucose poll is also the face's heartbeat, so the owner sees at once when the page goes to
   * another tab or the background, or comes back. A locked phone or tablet usually stops the page,
   * so its last poll is the hidden one sent here; a monitor that turns off sends nothing.
   */
  private readonly onVisibilityChange = () => void this.poll();

  /** Poll the face's firing alarms while `enabled`, as its owner set it. No-op during SSR. */
  watchAlerts(enabled: boolean): void {
    this.alertsWanted = enabled;
    if (typeof window === "undefined" || untrack(() => this.missing)) return;
    if (this.alertTimer) clearInterval(this.alertTimer);
    this.alertTimer = null;
    if (!enabled) {
      this.alerts = [];
      return;
    }
    void this.pollAlerts();
    this.alertTimer = setInterval(() => this.pollAlerts(), ALERT_POLL_INTERVAL_MS);
  }

  /**
   * Poll what the face's elements show beyond the latest reading, for the elements it has. No-op
   * during SSR.
   */
  watchFace(config: ClockFaceConfig | null): void {
    this.faceConfig = config;
    if (typeof window === "undefined" || untrack(() => this.missing)) return;
    this.stopFace();
    if (faceReadsData(config ?? undefined)) {
      void this.pollData();
      this.dataTimer = setInterval(() => this.pollData(), DATA_POLL_INTERVAL_MS);
    }
    if (faceDrawsChart(config ?? undefined)) {
      void this.pollChart();
      this.chartTimer = setInterval(() => this.pollChart(), CHART_POLL_INTERVAL_MS);
    }
  }

  /** Stop polling. */
  stop(): void {
    if (typeof document !== "undefined") {
      document.removeEventListener("visibilitychange", this.onVisibilityChange);
    }
    if (this.pollTimer) clearInterval(this.pollTimer);
    this.pollTimer = null;
    if (this.alertTimer) clearInterval(this.alertTimer);
    this.alertTimer = null;
    this.stopFace();
  }

  private stopFace(): void {
    if (this.dataTimer) clearInterval(this.dataTimer);
    this.dataTimer = null;
    if (this.chartTimer) clearInterval(this.chartTimer);
    this.chartTimer = null;
  }

  private async pollData(): Promise<void> {
    try {
      this.data = await clockFaceDataClient().getClockFaceData(this.clockId);
      this.failedDataPolls = 0;
      this.found();
    } catch (err) {
      if (this.endIfMissing(err)) return;
      // Keep the last values through a short outage, so one failed poll does not blank the clock.
      console.error("Failed to load public clock values:", err);
      if (++this.failedDataPolls >= STALE_AFTER_FAILED_POLLS) this.data = null;
    }
  }

  private async pollChart(): Promise<void> {
    try {
      const read = await clockFaceDataClient().getClockFaceChart(this.clockId);
      this.chart = read.chart ? transformChartData(read.chart) : null;
      this.predictions = read.predictions ? toPredictionData(read.predictions) : null;
      this.failedChartPolls = 0;
      this.chartError = null;
      this.found();
    } catch (err) {
      if (this.endIfMissing(err)) return;
      console.error("Failed to load public clock chart:", err);
      this.chartError = chartReadFailed();
      if (++this.failedChartPolls >= STALE_AFTER_FAILED_POLLS) {
        this.chart = null;
        this.predictions = null;
      }
    }
  }

  /** Record that someone at the clock saw an alarm, then show the face's answer. */
  async markSeen(excursionId: string): Promise<void> {
    try {
      await clockFaceAlertsClient().markClockAlertSeen(this.clockId, excursionId);
    } catch (err) {
      // The alarm closed or the press was throttled; the poll below shows which.
      console.error("Failed to record a clock alert as seen:", err);
    }
    await this.pollAlerts();
  }

  /** Acknowledge an alarm for everyone from the clock, then show the face's answer. */
  async acknowledge(excursionId: string): Promise<boolean> {
    return this.actOnAlert(() =>
      clockFaceAlertsClient().acknowledgeClockAlert(this.clockId, excursionId)
    );
  }

  /** Snooze an alarm for everyone from the clock, then show the face's answer. */
  async snooze(excursionId: string, minutes: number): Promise<boolean> {
    return this.actOnAlert(() =>
      clockFaceAlertsClient().snoozeClockAlert(this.clockId, excursionId, { minutes })
    );
  }

  private async actOnAlert(action: () => Promise<void>): Promise<boolean> {
    let done = false;
    try {
      await action();
      done = true;
    } catch (err) {
      // The alarm closed, the owner turned the action off, or the press was throttled; the poll
      // below shows the face's answer.
      console.error("Failed to act on a clock alert:", err);
    }
    await this.pollAlerts();
    return done;
  }

  private async pollAlerts(): Promise<void> {
    try {
      this.alerts = (await clockFaceAlertsClient().getClockAlerts(this.clockId)) ?? [];
      this.found();
    } catch (err) {
      if (this.endIfMissing(err)) return;
      // Keep showing the last answer: an alarm must not vanish on one failed poll.
      console.error("Failed to load public clock alerts:", err);
    }
  }

  /** A read of the face succeeded: the face exists. */
  private found(): void {
    this.notFoundSince = null;
    if (!this.missing) return;
    this.missing = false;
    this.pollEvery(this.pollInterval);
    this.watchAlerts(this.alertsWanted);
    this.watchFace(this.faceConfig);
  }

  /**
   * Whether `err` is the API's answer that the face does not exist, which the caller then does not
   * report. The clock shows that it cannot be found only once that answer has held for
   * {@link MISSING_AFTER_MS}; until then the caller keeps its last answer, as for any failed poll.
   */
  private endIfMissing(err: unknown): boolean {
    if (!isFaceNotFound(err)) return false;
    if (this.missing) return true;
    const now = Date.now();
    this.notFoundSince ??= now;
    if (now - this.notFoundSince < MISSING_AFTER_MS) return false;

    this.missing = true;
    if (this.alertTimer) clearInterval(this.alertTimer);
    this.alertTimer = null;
    this.stopFace();
    this.pollEvery(MISSING_POLL_INTERVAL_MS);
    this.readings = [];
    this.alerts = [];
    this.data = null;
    this.chart = null;
    this.predictions = null;
    this.chartError = null;
    return true;
  }

  private async poll(): Promise<void> {
    try {
      const visible = document.visibilityState === "visible";
      const asked = Date.now();
      const data = await clockFacesClient(clockScreenId()).getGlucose(this.clockId, visible);
      this.readings = data ?? [];
      const servedAt = data?.[0]?.serverMills;
      if (servedAt) readServerClock(servedAt, asked);
      this.found();
    } catch (err) {
      if (this.endIfMissing(err)) return;
      // A transient failure shouldn't blank the clock; keep the last good readings.
      console.error("Failed to load public clock glucose:", err);
    } finally {
      this.loaded = true;
    }
  }
}
