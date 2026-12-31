import { browser } from "$app/env";
import { createAuthenticatedFetch } from "./auth-interceptor";
import { initialReadsStash, takeInitialRead } from "#lib/stores/initial-reads.js";
import {
  BasalInjectionClient,
  BGCheckClient,
  BolusClient,
  CarbIntakeClient,
  ClockFaceAlertsClient,
  ClockFaceDataClient,
  ClockFacesClient,
  CurrentTherapyStateClient,
  DeviceEventClient,
  NoteClient,
  NotificationsClient,
  SensorGlucoseClient,
  TrackerLegacyFallbacksClient,
  TrackersClient,
} from "@nocturne/api-client";

type Http = NonNullable<ConstructorParameters<typeof SensorGlucoseClient>[1]>;

let http: Http | null = null;

/**
 * How long a browser-side read may wait before it fails, so a read that never answers cannot hold
 * what waits on it. It also bounds a prefetched read, which a signal passed later cannot reach.
 */
export const BROWSER_READ_DEADLINE_MS = 15_000;

function isRead(init: RequestInit | undefined): boolean {
  return (init?.method ?? "GET").toUpperCase() === "GET";
}

/** The caller's own signal, if any, and the read deadline: whichever comes first. */
function readSignal(init: RequestInit | undefined): AbortSignal {
  const deadline = AbortSignal.timeout(BROWSER_READ_DEADLINE_MS);
  if (!init?.signal) return deadline;
  const combined = new AbortController();
  for (const source of [init.signal, deadline]) {
    if (source.aborted) combined.abort(source.reason);
    else source.addEventListener("abort", () => combined.abort(source.reason), { once: true });
  }
  return combined.signal;
}

function aborted(signal: AbortSignal): Promise<never> {
  return new Promise((_, reject) => {
    if (signal.aborted) reject(signal.reason);
    else signal.addEventListener("abort", () => reject(signal.reason), { once: true });
  });
}

function browserHttp(): Http {
  if (!browser) {
    throw new Error(
      "Browser API clients should only be used in the browser. Use event.locals.apiClient in server-side code."
    );
  }
  http ??= {
    fetch: createAuthenticatedFetch((url, init) => {
      const signal = isRead(init) ? readSignal(init) : init?.signal;
      const prefetched = takeInitialRead(initialReadsStash(), url, init?.method);
      if (prefetched && signal) {
        prefetched.then((r) => (signal.aborted ? r.body?.cancel() : undefined)).catch(() => {});
        return Promise.race([prefetched, aborted(signal)]);
      }
      if (prefetched) return prefetched;
      return window.fetch(url, { ...init, signal, credentials: "include" });
    }),
  };
  return http;
}

export const basalInjectionClient = () => new BasalInjectionClient("", browserHttp());
export const bgCheckClient = () => new BGCheckClient("", browserHttp());
export const bolusClient = () => new BolusClient("", browserHttp());
export const carbIntakeClient = () => new CarbIntakeClient("", browserHttp());
export const clockFaceAlertsClient = () => new ClockFaceAlertsClient("", browserHttp());
export const clockFaceDataClient = () => new ClockFaceDataClient("", browserHttp());

/** The clock's client for one screen; `ClockFacesController.ScreenHeader` says why it is a header. */
export const clockFacesClient = (screen: string) => {
  const { fetch } = browserHttp();
  return new ClockFacesClient("", {
    fetch: (url, init) =>
      fetch(url, { ...init, headers: { ...init?.headers, "X-Clock-Screen": screen } }),
  });
};

export const currentTherapyStateClient = () => new CurrentTherapyStateClient("", browserHttp());
export const deviceEventClient = () => new DeviceEventClient("", browserHttp());
export const noteClient = () => new NoteClient("", browserHttp());
export const notificationsClient = () => new NotificationsClient("", browserHttp());
export const sensorGlucoseClient = () => new SensorGlucoseClient("", browserHttp());
export const trackerLegacyFallbacksClient = () =>
  new TrackerLegacyFallbacksClient("", browserHttp());
export const trackersClient = () => new TrackersClient("", browserHttp());

/** Drops the shared fetch so the next client is built on a fresh one. */
export function resetBrowserClients(): void {
  http = null;
}
