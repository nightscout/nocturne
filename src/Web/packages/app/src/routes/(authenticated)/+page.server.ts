import { redirect, type Cookies } from "@sveltejs/kit";
import type { PageServerLoad } from "./$types";
import { getOriginalProto } from "#lib/server/request-host.js";
import { resolveSingleTenantLanding } from "#lib/utils/tenant-host.js";
import { classifyRequestHost } from "#lib/server/tenantless-host.js";
import { transformChartData, type TransformedChartData } from "@nocturne/charts/core";
import { hasPlotSize, renderPlotSnapshot } from "#lib/server/plot-snapshot.js";
import {
  displayPreferenceLayers,
  displayPreferenceSources,
} from "#lib/server/display-preference-layers.js";
import { showsPredictions } from "#lib/types/dashboard-widgets.js";
import { getSummary } from "#lib/api/generated/summaries.generated.remote.js";
import { firstReadingOf } from "#lib/stores/first-reading.js";
import { dashboardTopWidgets } from "#lib/stores/appearance-store.svelte.js";
import {
  dashboardStatisticsOf,
  showsStatistics,
  type DashboardStatistics,
} from "#lib/components/dashboard/dashboard-statistics.js";
import type { V4SummaryResponse } from "#lib/api/index.js";

// Hours of data to fetch (matches GLUCOSE_CHART_FETCH_HOURS)
const TOTAL_HOURS = 48;
// The live chart's window when the tenant sets none (focusHours in +page.svelte).
const DEFAULT_LOOKBACK_HOURS = 12;
// How long the current reading and the status pills may hold the document back.
const FIRST_SUMMARY_LIMIT_MS = 1500;

export const load: PageServerLoad = async ({ locals, request, parent, cookies, isDataRequest }) => {
  const { apiClient } = locals;

  // Only the apex and a reserved dashboard slug can be tenantless, so on any other host the
  // chart fetches start now instead of behind the layout chain's status and onboarding calls.
  // A viewer the layout will redirect to sign-in is left out, so it spends no chart queries.
  const { kind } = classifyRequestHost(request);
  const maybeTenantless = kind === "apex" || kind === "dashboard-slug";
  const chart =
    !maybeTenantless && (locals.isAuthenticated || locals.isShareHost)
      ? loadChartData(apiClient)
      : null;
  // A document's first render draws the chart as it will stay: the window the tenant set and
  // the forecast's room, not the defaults the client queries would correct a second later. A
  // client navigation reads them from those queries' cache.
  const chartSettings = chart && !isDataRequest ? loadChartSettings(apiClient) : null;
  const summary = chart && !isDataRequest && !locals.isShareHost ? readSummary() : null;
  const statistics = summary && !locals.isGuestSession ? readStatistics(locals, cookies) : null;

  // `parent()` in a server data request reruns every ancestor server load, invalidated or not,
  // so a client navigation to the dashboard would repeat the layouts' API calls. Only a host
  // that can be tenantless needs their answer.
  const { tenantless, baseDomain, dashboardSlugs } = maybeTenantless
    ? await parent()
    : { tenantless: false, baseDomain: null, dashboardSlugs: [] };

  // A tenantless host serves the cross-tenant overview instead of one tenant's dashboard, so
  // there is no tenant whose chart data could be loaded here. The overview itself is fetched
  // client-side by the same remote query /people uses.
  if (tenantless) {
    const landing = resolveSingleTenantLanding(
      await getReachableTenants(apiClient),
      baseDomain,
      getOriginalProto(request) + ":",
      dashboardSlugs
    );
    if (landing) throw redirect(303, landing, { external: true });

    return { initialChartData: null };
  }

  const loaded = chart ?? (maybeTenantless ? loadChartData(apiClient) : null);
  if (!loaded) return { initialChartData: null };
  // Only the reading and the values beside it hold a document back. Whatever else has not been read
  // by then is sent after the page, which shows a placeholder for it.
  // A share, or a client navigation, shows no summary with the page, so there the chart holds it back.
  const firstSummary = await summary;
  const ready = <T>(promise: Promise<T>) => (summary ? ifSettled(promise) : promise);
  const [chartData, readyStatistics, readySettings] = await Promise.all([
    ready(loaded.chartData),
    statistics && ready(statistics),
    chartSettings && ready(chartSettings),
  ]);
  const settings = readySettings === PENDING ? null : readySettings;

  // A share or guest viewer reads the owner's presentation, which this load does not fetch.
  const plotSnapshot =
    chartData !== PENDING &&
    settings &&
    !locals.isShareHost &&
    !locals.isGuestSession &&
    hasPlotSize(cookies)
      ? renderPlotSnapshot({
          chartData,
          nowMs: Date.now(),
          lookbackHours:
            settings.uiSettings?.features?.display?.focusHours ?? DEFAULT_LOOKBACK_HOURS,
          predictions:
            settings.predictionsAvailable === true && showsPredictions(settings.uiSettings),
          cookies,
          preferenceLayers: displayPreferenceLayers(
            displayPreferenceSources(locals, cookies, null)
          ),
        })
      : null;

  return {
    initialChartData: chartData === PENDING ? null : chartData,
    streamedChartData: chartData === PENDING ? loaded.chartData : null,
    initialUiSettings: settings?.uiSettings ?? null,
    initialPredictionsAvailable: settings?.predictionsAvailable ?? null,
    plotSnapshot,
    firstReading: firstSummary && firstReadingOf(firstSummary, Date.now()),
    firstSummary,
    statistics: readyStatistics === PENDING ? statistics : readyStatistics,
    initialWindowStart: loaded.windowStart,
  };
};

const PENDING = Symbol("pending");

/** The promise's value when it has settled by now, else {@link PENDING}. */
function ifSettled<T>(promise: Promise<T>): Promise<T | typeof PENDING> {
  return Promise.race([
    promise,
    new Promise<typeof PENDING>((resolve) => setImmediate(resolve, PENDING)),
  ]);
}

/**
 * The tenant's dashboard settings and whether forecasts can be made, as the page's `getUiSettings`
 * and the chart's `getPredictionStatus` would answer. Each is null when it cannot be read; the
 * client queries then decide, as before.
 */
async function loadChartSettings(apiClient: App.Locals["apiClient"]) {
  const [uiSettings, predictionsAvailable] = await Promise.all([
    apiClient.uiSettings.getUISettings().catch((err: unknown) => {
      console.error("Error loading UI settings:", err);
      return null;
    }),
    apiClient.predictions
      .getStatus()
      .then((status) => status.available ?? false)
      .catch((err: unknown) => {
        console.error("Error checking prediction status:", err);
        return null;
      }),
  ]);
  return { uiSettings, predictionsAvailable };
}

/**
 * The summary the document shows before any script runs: the current reading and the status pills.
 * Read through the page's own query, so the browser starts with the same answer. Null when it
 * cannot be read, or not within {@link FIRST_SUMMARY_LIMIT_MS}: the page then waits for the
 * browser's read.
 */
async function readSummary(): Promise<V4SummaryResponse | null> {
  let limit: ReturnType<typeof setTimeout> | undefined;
  try {
    return await Promise.race([
      getSummary(),
      new Promise<null>((resolve) => {
        limit = setTimeout(resolve, FIRST_SUMMARY_LIMIT_MS, null);
      }),
    ]);
  } catch (err: unknown) {
    console.error("Error loading the first summary:", err);
    return null;
  } finally {
    clearTimeout(limit);
  }
}

/**
 * What the statistics tiles show, for a viewer whose grid has one. Null when it cannot be read: the
 * tiles then ask for it themselves.
 */
async function readStatistics(
  locals: App.Locals,
  cookies: Cookies
): Promise<DashboardStatistics | null> {
  const layers = displayPreferenceLayers(displayPreferenceSources(locals, cookies, null));
  if (!showsStatistics(dashboardTopWidgets.resolve(layers))) return null;
  try {
    return dashboardStatisticsOf(await locals.apiClient.statistics.getMultiPeriodStatistics());
  } catch (err: unknown) {
    console.error("Error loading the dashboard statistics:", err);
    return null;
  }
}

/**
 * Starts the chart's whole window as one read. The API answers 48 hours in the time it takes for
 * six, so splitting off the recent hours only repeats its fixed cost. Settles to null on failure,
 * so a promise left unawaited by a redirect never rejects unhandled.
 */
function loadChartData(apiClient: App.Locals["apiClient"]) {
  const intervalMs = 5 * 60 * 1000;
  const endTime = Math.ceil(Date.now() / intervalMs) * intervalMs;
  const windowStart = endTime - TOTAL_HOURS * 60 * 60 * 1000;

  const chartData = (async (): Promise<TransformedChartData | null> => {
    try {
      const data = await apiClient.chartData.getDashboardChartData(windowStart, endTime, 5, false);
      return transformChartData(data);
    } catch (err) {
      console.error("Error loading chart data:", err);
      return null;
    }
  })();

  return { chartData, windowStart };
}

/**
 * The tenants this subject can go to, or an empty list if the list cannot be fetched.
 *
 * The bare list, not the overview: all that is wanted here is how many there are and what the sole
 * one is called, and the overview aggregates each tenant's latest glucose to answer that.
 * PeoplePage fetches the aggregate itself once the page renders.
 *
 * The overview is further narrowed to tenants the current token can read glucose from, which no
 * field of TenantDto can express, so this list cannot match it.
 *
 * A failure here must not block the dashboard: it only costs the single-tenant shortcut.
 */
async function getReachableTenants(apiClient: App.Locals["apiClient"]) {
  try {
    return await apiClient.myTenants.getMyTenants(true);
  } catch (err) {
    console.error("Error loading the tenant list:", err);
    return [];
  }
}
