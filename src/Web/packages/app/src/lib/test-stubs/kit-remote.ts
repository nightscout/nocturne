/**
 * Remote modules on Kit's own `query` and `command`, for a test of what the reactivity of Kit's
 * client does to a page: `./remote-resource` mirrors only part of it. A test mocks the three Kit
 * modules `./kit-client` names, and the remote modules with {@link remoteModule}.
 */
import { vi } from "vitest";
// @ts-expect-error -- Kit publishes no path to it
import * as transport from "../../../node_modules/@sveltejs/kit/src/runtime/app/internal/transport.js";
import { router } from "./kit-client";

/**
 * What each remote function answers, by name. A test may change it while the page is open. A
 * promise leaves the request open until it resolves.
 */
export const answers: Record<string, unknown> = {};
/** The name of each request sent, in order. */
export const sent: string[] = [];
/**
 * The queries each command refreshes on the server, by name. Its answer carries what {@link answers}
 * then holds for each argument they were asked with.
 */
export const refreshedBy: Record<string, string[]> = {};
/** The keys each query was asked for, by name. */
const asked = new Map<string, Set<string>>();

export async function remoteModule(names: { queries?: string[]; commands?: string[] }) {
  const { query } =
    // @ts-expect-error -- Kit publishes no path to it
    await import("../../../node_modules/@sveltejs/kit/src/runtime/client/remote-functions/query/index.js");
  const { command } =
    // @ts-expect-error -- Kit publishes no path to it
    await import("../../../node_modules/@sveltejs/kit/src/runtime/client/remote-functions/command.svelte.js");
  return Object.fromEntries([
    ...(names.queries ?? []).map((name) => [name, query(`h/${name}`)]),
    ...(names.commands ?? []).map((name) => [name, command(`h/${name}`)]),
  ]);
}

/** How many calls of one command are answered. */
const ANSWER_LIMIT = 3;

/** Answers every remote request from {@link answers}, and gathers the page's uncaught errors. */
export function answerRemotes(): { errors: string[]; stop(): void } {
  sent.length = 0;
  asked.clear();
  router.query_map.clear();
  const realFetch = window.fetch.bind(window);
  vi.spyOn(window, "fetch").mockImplementation(async (input, init) => {
    if (!String(input).includes("/remote/")) return realFetch(input, init);
    const [id, payload = ""] = String(input).split("/remote/")[1].split("?payload=");
    const name = id.split("/")[1];
    sent.push(name);
    // Each answer to a looping command starts the loop again, which would hang the test.
    if (init?.method === "POST" && sent.filter((other) => other === name).length > ANSWER_LIMIT)
      return new Promise(() => {});
    if (init?.method !== "POST") {
      const key = `${id}/${payload}`;
      asked.set(name, (asked.get(name) ?? new Set()).add(key));
      const value = await answers[name];
      return Response.json({
        type: "result",
        data: transport.stringify({ q: { [key]: { v: value } } }),
      });
    }
    const value = await answers[name];
    const q: Record<string, { v: unknown }> = {};
    for (const query of refreshedBy[name] ?? [])
      for (const key of asked.get(query) ?? []) q[key] = { v: await answers[query] };
    return Response.json({ type: "result", data: transport.stringify({ _: value, q }) });
  });
  const errors: string[] = [];
  const onError = (event: ErrorEvent | PromiseRejectionEvent) => {
    const error: unknown = "reason" in event ? event.reason : event.error;
    errors.push(error instanceof Error ? error.message : String(error));
    event.preventDefault();
  };
  window.addEventListener("error", onError);
  window.addEventListener("unhandledrejection", onError);
  return {
    errors,
    stop() {
      window.removeEventListener("error", onError);
      window.removeEventListener("unhandledrejection", onError);
      vi.restoreAllMocks();
    },
  };
}
