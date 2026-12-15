/** The status probe every Nocturne server lets any origin read (StatusProbeCorsPolicy). */
// @wc-ignore
export const PROBE_PATH = "/api/v4/status/probe";

const TIMEOUT_MS = 10_000;

export type ApiCheckResult =
    /** Nocturne answered. */
    | { kind: "ok"; version: string }
    /** Something answered at the address, but not Nocturne. */
    | { kind: "not-nocturne" }
    /** The address answered with an error status that any origin may read: a proxy, or not Nocturne. */
    | { kind: "status"; status: number }
    /**
     * The server answers over HTTPS, but the browser cannot read the probe's answer: the answer has
     * no CORS header, as from a proxy whose upstream is down (502) or a release without the probe.
     */
    | { kind: "blocked" }
    /** The browser cannot reach the server: DNS, the TLS certificate, or a closed port. */
    | { kind: "unreachable" }
    | { kind: "timeout" };

function isTimeout(error: unknown): boolean {
    return error instanceof DOMException && (error.name === "TimeoutError" || error.name === "AbortError");
}

function readProbe(body: unknown): ApiCheckResult {
    if (typeof body !== "object" || body === null || !("name" in body) || !("version" in body)) {
        return { kind: "not-nocturne" };
    }
    return body.name === "Nocturne" && typeof body.version === "string"
        ? { kind: "ok", version: body.version }
        : { kind: "not-nocturne" };
}

/** Asks the reader's server, from the reader's browser, whether Nocturne answers. */
export async function checkSite(host: string, fetchImpl: typeof fetch = fetch): Promise<ApiCheckResult> {
    let response: Response;
    try {
        response = await fetchImpl(`https://${host}${PROBE_PATH}`, {
            mode: "cors",
            credentials: "omit",
            cache: "no-store",
            signal: AbortSignal.timeout(TIMEOUT_MS),
        });
    } catch (error) {
        if (isTimeout(error)) return { kind: "timeout" };
        if (!(error instanceof TypeError)) throw error;
        return reachable(host, fetchImpl);
    }

    if (!response.ok) return { kind: "status", status: response.status };
    try {
        return readProbe(await response.json());
    } catch (error) {
        if (error instanceof SyntaxError) return { kind: "not-nocturne" };
        throw error;
    }
}

/**
 * A failed fetch does not say why. A no-cors request, whose answer the page cannot read but which
 * succeeds whenever the server answers over HTTPS, separates a server that answered without a
 * CORS header from one the browser could not reach.
 */
async function reachable(host: string, fetchImpl: typeof fetch): Promise<ApiCheckResult> {
    try {
        await fetchImpl(`https://${host}/`, {
            mode: "no-cors",
            credentials: "omit",
            cache: "no-store",
            signal: AbortSignal.timeout(TIMEOUT_MS),
        });
        return { kind: "blocked" };
    } catch (error) {
        if (isTimeout(error)) return { kind: "timeout" };
        if (!(error instanceof TypeError)) throw error;
        return { kind: "unreachable" };
    }
}
