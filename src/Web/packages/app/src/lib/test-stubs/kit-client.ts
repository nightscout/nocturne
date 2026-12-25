/**
 * The parts of Kit's client that need a started app, for a browser test that runs Kit's own query
 * code: how a query takes answers that come late or out of order, which `./remote-resource` does
 * not mirror. The test mocks these modules under `@sveltejs/kit/src/runtime` with the exports of
 * the same purpose here, and makes its remote functions with Kit's `query(id)` and `command(id)`:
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
  /** The query or command it is for. */
  id: string;
  answer(value: unknown): void;
  fail(): void;
}

/** Leaves each remote request open, in the order they were sent. Restore the mocks after. */
export function openRequests(): OpenRequest[] {
  const requests: OpenRequest[] = [];
  vi.spyOn(window, "fetch").mockImplementation(
    (input, init) =>
      new Promise((resolve) => {
        const [id, search] = String(input).split("/remote/")[1].split("?");
        const payload = new URLSearchParams(search).get("payload") ?? "";
        const respond = (body: object) => resolve(Response.json(body));
        requests.push({
          id,
          answer: (value) =>
            respond({
              type: "result",
              data: transport.stringify(
                init?.method === "POST"
                  ? { _: value }
                  : { q: { [`${id}/${payload}`]: { v: value } } }
              ),
            }),
          fail: () => respond({ type: "error", error: { status: 500, message: "down" } }),
        });
      })
  );
  return requests;
}
