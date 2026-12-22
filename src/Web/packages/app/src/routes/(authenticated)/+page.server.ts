import { redirect } from "@sveltejs/kit";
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
import { firstReadingOf, type FirstReading } from "#lib/stores/first-reading.js";

// Hours of data to fetch (matches GLUCOSE_CHART_FETCH_HOURS)
const TOTAL_HOURS = 48;
// The live chart's window when the tenant sets none (focusHours in +page.svelte).
const DEFAULT_LOOKBACK_HOURS = 12;
// How long the current reading may hold the document back.
const FIRST_READING_LIMIT_MS = 1500;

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
  const firstReading = chart && !isDataRequest && !locals.isShareHost ? readFirstReading() : null;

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
  const [chartData, settings] = await Promise.all([loaded.chartData, chartSettings]);

  // A share or guest viewer reads the owner's presentation, which this load does not fetch.
  const plotSnapshot =
    settings && !locals.isShareHost && !locals.isGuestSession && hasPlotSize(cookies)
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
    initialChartData: chartData,
    initialUiSettings: settings?.uiSettings ?? null,
    initialPredictionsAvailable: settings?.predictionsAvailable ?? null,
    plotSnapshot,
    firstReading: await firstReading,
    initialWindowStart: loaded.windowStart,
  };
};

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
 * The reading the document shows before any script runs. Read through the page's own query, so the
 * browser starts with the same answer. Null when it cannot be read, or not within
 * {@link FIRST_READING_LIMIT_MS}: the tile then waits for the browser's read.
 */
async function readFirstReading(): Promise<FirstReading | null> {
  let limit: ReturnType<typeof setTimeout> | undefined;
  try {
    const summary = await Promise.race([
      getSummary(),
      new Promise<null>((resolve) => {
        limit = setTimeout(resolve, FIRST_READING_LIMIT_MS, null);
      }),
    ]);
    return summary && firstReadingOf(summary, Date.now());
  } catch (err: unknown) {
    console.error("Error loading the first reading:", err);
    return null;
  } finally {
    clearTimeout(limit);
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
