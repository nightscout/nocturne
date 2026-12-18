import {
  AlertsClient,
  MyPermissionsClient,
  NotificationsClient,
  SummaryClient,
  UserPreferencesClient,
} from "@nocturne/api-client";
import { accessToken, plainHttp } from "./session";
import { setServer } from "./sveltekit/app-paths";

export const REQUEST_TIMEOUT_MS = 15_000;

/** A caller's signal still aborts the request; the deadline is added to it, not put in its place. */
function withDeadline(init?: RequestInit): RequestInit {
  const deadline = AbortSignal.timeout(REQUEST_TIMEOUT_MS);
  return { ...init, signal: init?.signal ? AbortSignal.any([init.signal, deadline]) : deadline };
}

/**
 * `fetch` for the generated clients on the linked server. A 401 means the access token was
 * refused before it expired (revoked, or the server's keys changed), so it refreshes once and
 * sends the request again. A data read that gets no answer in `REQUEST_TIMEOUT_MS` is aborted, so
 * it cannot hold a background pass. The token requests in `session.ts` carry no deadline.
 */
export function authedHttp(server: string) {
  return {
    async fetch(url: RequestInfo, init?: RequestInit): Promise<Response> {
      const { token } = await accessToken();
      const response = await plainHttp(token).fetch(url, withDeadline(init));
      if (response.status !== 401) return response;
      const refreshed = await accessToken({ force: true });
      if (refreshed.server !== server) return response;
      return plainHttp(refreshed.token).fetch(url, withDeadline(init));
    },
  };
}

/** The generated v4 clients for the linked server. */
export async function nocturne() {
  const { server } = await accessToken();
  // The app code the extension runs resolves its pages against this site.
  setServer(server);
  const http = authedHttp(server);
  return {
    server,
    alerts: new AlertsClient(server, http),
    notifications: new NotificationsClient(server, http),
    permissions: new MyPermissionsClient(server, http),
    preferences: new UserPreferencesClient(server, http),
    summary: new SummaryClient(server, http),
  };
}

export type Nocturne = Awaited<ReturnType<typeof nocturne>>;
