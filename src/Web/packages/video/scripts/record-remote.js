/**
 * What a capture records from a live page: every remote function's answer, by the argument it was
 * asked with, and by phase (how many of a film's actions had run when the request went out).
 */
import { parse, stringify } from "devalue";
import { argKey } from "../src/replay/arg-key.js";
import { isRemote, watchRemoteCalls } from "./remote-calls.js";

/** Where a capture opens the app: no film shows it, and it asks for little. */
const START = "/settings/appearance";

/**
 * Starts recording on `page`. `transform` rewrites each devalue-encoded result before it is kept.
 * Call `setPhase(k)` before the film's kth action and `stop()` once the page has settled; `phases`
 * holds what was recorded, one `{ asked, answers }` per phase.
 *
 * Bodies are read through a route, as the inspector drops a large one (90 days of readings) before
 * it can be read back. Responses can arrive out of order, so the order comes from the requests.
 */
export async function recordRemote(page, { label, transform = (encoded) => encoded }) {
  const phases = [{ asked: {}, answers: {} }];
  let current = 0;
  /** Keeps a query's answer from SvelteKit's own store of them, keyed `hash/name/payload`. */
  const keep = ({ asked, answers }, key, entry) => {
    if (entry.e) return;
    const [, query, payload = ""] = key.split("/");
    asked[query] ??= [];
    if (!asked[query].includes(payload)) asked[query].push(payload);
    answers[query] ??= {};
    answers[query][payload] = transform(stringify(entry.v));
  };
  const record = async (intercepted) => {
    const url = new URL(intercepted.request().url());
    const fn = url.pathname.split("/").pop();
    const { asked, answers } = phases[current];
    const payload = url.searchParams.get("payload") ?? "";
    asked[fn] ??= [];
    if (!asked[fn].includes(payload)) asked[fn].push(payload);
    // Node cannot resolve a tenant's *.localhost name, so the fetch goes to the loopback address
    // and names the tenant in the Host header.
    const direct = new URL(url);
    if (direct.hostname.endsWith(".localhost")) direct.hostname = "127.0.0.1";
    const headers = { ...intercepted.request().headers(), host: url.host };
    const response = await intercepted.fetch({ url: direct.href, headers });
    const text = await response.text();
    await intercepted.fulfill({ response, body: text });
    const body = response.ok() ? JSON.parse(text) : null;
    // `data` encodes `{ _: result, q: { [key]: { v } | { e } } }`: the answer and the queries a
    // command refreshed in its own response (SvelteKit's single-flight mutation). The page never
    // asks for those again, so they are recorded as answers of this phase.
    const data = body?.type === "result" ? parse(body.data) : null;
    if (!data || !("_" in data)) {
      console.warn(
        `${label}: ${fn} answered ${response.status()} ${body?.type ?? ""}; not recorded`
      );
      return;
    }
    answers[fn] ??= {};
    answers[fn][payload] = transform(stringify(data._));
    for (const [key, entry] of Object.entries(data.q ?? {})) keep(phases[current], key, entry);
  };
  const calls = watchRemoteCalls(page);
  await page.route(isRemote, record);
  // From December to January the app announces the year in review over any page, once. No film shows it.
  const announcement = page.getByTestId("wrapped-announcement");
  await page.removeLocatorHandler(announcement);
  await page.addLocatorHandler(announcement, () => page.keyboard.press("Escape"));
  return {
    phases,
    /**
     * Opens `path` as a link in the app does. A page the server renders gets its answers with the
     * document and asks for none of them; one the app opens itself asks for each, which `record`
     * sees. What the start page and the shell around both hold already is not asked for again, so
     * it is read from the start page's document.
     */
    async open(base, path, timeout) {
      await page.goto(`${base}${START}`, { waitUntil: "networkidle", timeout });
      const inlined = await page.evaluate(() => {
        const name = Object.keys(globalThis).find((key) => key.startsWith("__sveltekit_"));
        return globalThis[name]?.data?.q ?? {};
      });
      for (const [key, entry] of Object.entries(inlined)) keep(phases[current], key, entry);
      await page.evaluate((href) => {
        const link = Object.assign(document.createElement("a"), { href });
        document.body.append(link);
        link.click();
        link.remove();
      }, path);
      await page.waitForURL((url) => url.pathname === new URL(path, base).pathname, { timeout });
      await calls.quiet();
    },
    setPhase(k) {
      phases[k] = { asked: {}, answers: {} };
      current = k;
    },
    /** Ends the recording once every call has been answered. */
    async stop() {
      await calls.quiet();
      calls.stop();
      await page.unroute(isRemote, record);
    },
  };
}

/** Scrolls the app's own scroll container, as some cards load their data only once in view. */
export async function scrollThrough(page, steps) {
  const calls = watchRemoteCalls(page);
  await page.mouse.move(900, 500);
  for (let step = 0; step < steps; step++) {
    await page.mouse.wheel(0, 700);
    await page.waitForTimeout(150);
  }
  await calls.quiet();
  calls.stop();
}

/**
 * One phase's answers: `results` holds one per function; a function the page called with several
 * arguments (the two periods of a comparison) also keeps every answer, in call order, under
 * `calls`, and the argument each answered, under `args`.
 */
export function answersOf({ asked, answers }) {
  const results = {};
  const calls = {};
  const args = {};
  for (const [fn, byPayload] of Object.entries(answers)) {
    const payloads = (asked[fn] ?? []).filter((payload) => payload in byPayload);
    results[fn] = byPayload[payloads.at(-1)] ?? Object.values(byPayload).at(-1);
    if (payloads.length > 1) {
      calls[fn] = payloads.map((payload) => byPayload[payload]);
      args[fn] = payloads.map(payloadKey);
    }
  }
  return { results, ...(Object.keys(calls).length ? { calls, args } : {}) };
}

/** SvelteKit's own types in a remote function's argument: a sorted object, map or set. */
const revivers = {
  __skrao: (value) => value,
  __skram: (entries) =>
    new Map(entries.map(([key, value]) => [parse(key, revivers), parse(value, revivers)])),
  __skras: (items) => new Set(items.map((item) => parse(item, revivers))),
};

/** The key replay gives the argument a request URL's `payload` carries (base64url devalue). */
function payloadKey(payload) {
  if (!payload) return "";
  return argKey(parse(Buffer.from(payload, "base64url").toString("utf8"), revivers));
}
