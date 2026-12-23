/**
 * The parts of Kit's client that need a started app, for a browser test that runs Kit's own query
 * code: how a query takes answers that come late or out of order, which `./remote-resource` does
 * not mirror. The test mocks these modules under `@sveltejs/kit/src/runtime` with the exports of
 * the same purpose here, and makes its queries with Kit's `query(id)`:
 *
 * - `client/client.js`: {@link router}
 * - `app/state/client.svelte.js`: {@link state}
 * - `app/paths/client.js`: {@link paths}
 */
import { vi } from "vitest";
// @ts-expect-error -- Kit publishes no path to it
import * as transport from "../../../node_modules/@sveltejs/kit/src/runtime/app/internal/transport.js";

transport.init_transport({});

interface CachedQuery {
  resource: { refresh(): Promise<void> };
}

export const router = {
  app: { decoders: {} },
  query_map: new Map<string, Map<string, CachedQuery>>(),
  live_query_map: new Map(),
  query_responses: {},
  _goto: () => {},
  handle_error: async (error: { body: object }) => error.body,
};
export const state = {
  navigating: null,
  page: { url: new URL("http://localhost/") },
  notify_version: () => {},
};
export const paths = { base: "", app_dir: "_app" };

/** Reads every query again, as Kit's `refreshAll` does. */
export function refreshEveryQuery(): void {
  for (const entries of router.query_map.values()) {
    for (const { resource } of entries.values()) resource.refresh().catch(() => {});
  }
}

export interface OpenRequest {
  answer(value: unknown): void;
  fail(): void;
}

/** Leaves each request of the query `id` open, in the order they were sent. Restore the mocks after. */
export function openRequests(id: string): OpenRequest[] {
  const requests: OpenRequest[] = [];
  vi.spyOn(window, "fetch").mockImplementation(
    () =>
      new Promise((resolve) => {
        const respond = (body: object) => resolve(Response.json(body));
        requests.push({
          answer: (value) =>
            respond({
              type: "result",
              data: transport.stringify({ q: { [`${id}/`]: { v: value } } }),
            }),
          fail: () => respond({ type: "error", error: { status: 500, message: "down" } }),
        });
      })
  );
  return requests;
}
