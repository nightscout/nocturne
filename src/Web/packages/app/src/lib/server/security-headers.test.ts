import { execFileSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { describe, expect, it } from "vitest";
import { CSP_REPORT_URI, KIT_CSP } from "./content-security-policy";
import { applySecurityHeaders, parseFrameAncestors } from "./security-headers";

function apply(
  pathname: string,
  {
    isShareHost = false,
    isWrappedHost = false,
    frameAncestors = [] as string[],
    reportOnly = false,
    initial = {} as HeadersInit,
  } = {}
): Headers {
  const headers = new Headers(initial);
  applySecurityHeaders(headers, {
    isShareHost,
    isWrappedHost,
    pathname,
    frameAncestors,
    reportOnly,
  });
  return headers;
}

describe("applySecurityHeaders", () => {
  it("forbids content sniffing on every response", () => {
    expect(apply("/").get("X-Content-Type-Options")).toBe("nosniff");
    expect(apply("/api/v4/alert-sounds/x/stream").get("X-Content-Type-Options")).toBe("nosniff");
    expect(apply("/", { isShareHost: true }).get("X-Content-Type-Options")).toBe("nosniff");
  });

  it("lets no shared cache keep a response that names no cache of its own", () => {
    for (const path of ["/alerts/x.css", "/api/v1/entries/sgv.csv", "/"]) {
      expect(apply(path).get("Cache-Control")).toBe("private, no-cache");
      expect(apply(path, { isShareHost: true }).get("Cache-Control")).toBe("private, no-cache");
      expect(apply(path, { isWrappedHost: true }).get("Cache-Control")).toBe("private, no-cache");
    }
  });

  it("keeps the cache a response names", () => {
    for (const cache of ["public, max-age=60", "private, max-age=60", "no-store"]) {
      expect(apply("/x", { initial: { "Cache-Control": cache } }).get("Cache-Control")).toBe(cache);
    }
  });

  it("forbids framing the signed-in app when no frame ancestors are configured", () => {
    const headers = apply("/settings/alerts");
    expect(headers.get("X-Frame-Options")).toBe("DENY");
    expect(headers.has("Content-Security-Policy")).toBe(false);
  });

  it("lets anyone frame the clock face, and only the clock face", () => {
    expect(apply("/clock/abc123").has("X-Frame-Options")).toBe(false);
    expect(apply("/clock/abc123/").has("X-Frame-Options")).toBe(false);
    expect(apply("/clock/config/abc123").get("X-Frame-Options")).toBe("DENY");
    expect(apply("/clock/abc123/__data.json").get("X-Frame-Options")).toBe("DENY");
    expect(apply("/clock").get("X-Frame-Options")).toBe("DENY");
    expect(apply("/clockwork").get("X-Frame-Options")).toBe("DENY");
  });

  it("lets anyone frame a share host, whatever the path", () => {
    for (const path of ["/", "/reports/agp", "/clock/config/abc123"]) {
      const headers = apply(path, {
        isShareHost: true,
        frameAncestors: ["https://ha.example.com"],
      });
      expect(headers.has("X-Frame-Options")).toBe(false);
      expect(headers.has("Content-Security-Policy")).toBe(false);
    }
  });

  it("drops a proxied response's X-Frame-Options where framing is allowed", () => {
    const initial = { "X-Frame-Options": "DENY" };
    expect(apply("/api/v4/x", { isShareHost: true, initial }).has("X-Frame-Options")).toBe(false);
  });

  it("names the configured frame ancestors instead of forbidding framing", () => {
    const headers = apply("/", { frameAncestors: ["https://ha.example.com:8123"] });
    expect(headers.has("X-Frame-Options")).toBe(false);
    expect(headers.get("Content-Security-Policy")).toBe(
      "frame-ancestors 'self' https://ha.example.com:8123"
    );
  });

  it("sends the origin only, cross-origin, off the share host", () => {
    expect(apply("/").get("Referrer-Policy")).toBe("strict-origin-when-cross-origin");
    expect(apply("/").has("X-Robots-Tag")).toBe(false);
  });

  it("keeps a referrer policy a proxied response already chose", () => {
    const initial = { "Referrer-Policy": "no-referrer" };
    expect(apply("/api/x", { initial }).get("Referrer-Policy")).toBe("no-referrer");
  });

  it("sends no referrer and asks not to be indexed on the share host", () => {
    const headers = apply("/", { isShareHost: true, initial: { "Referrer-Policy": "unsafe-url" } });
    expect(headers.get("Referrer-Policy")).toBe("no-referrer");
    expect(headers.get("X-Robots-Tag")).toBe("noindex, nofollow");
  });

  it("sends no referrer, asks not to be indexed or archived, and is not framed on the wrapped host", () => {
    const headers = apply("/0123456789abcdef", {
      isWrappedHost: true,
      frameAncestors: ["https://ha.example.com"],
      initial: { "Referrer-Policy": "unsafe-url" },
    });
    expect(headers.get("Referrer-Policy")).toBe("no-referrer");
    expect(headers.get("X-Robots-Tag")).toBe("noindex, nofollow, noarchive");
    expect(headers.get("X-Frame-Options")).toBe("DENY");
    expect(headers.get("X-Content-Type-Options")).toBe("nosniff");
  });
});

describe("Content-Security-Policy", () => {
  const CSP = "Content-Security-Policy";
  const FROM_KIT = "script-src 'self' 'nonce-abc'; font-src 'self'; report-uri /api/otel/errors";

  it("keeps SvelteKit's policy and adds the configured frame ancestors as a second one", () => {
    const headers = apply("/", {
      frameAncestors: ["https://ha.example.com"],
      initial: { [CSP]: FROM_KIT },
    });
    expect(headers.get(CSP)).toBe(`${FROM_KIT}, frame-ancestors 'self' https://ha.example.com`);
  });

  it("protects the wrapped host too, whose pages report nothing", () => {
    for (const policy of [
      FROM_KIT,
      "script-src 'self' 'nonce-abc'; report-uri /api/otel/errors; font-src 'self'",
    ]) {
      const headers = apply("/0123456789abcdef", {
        isWrappedHost: true,
        initial: { [CSP]: policy },
      });
      expect(headers.get(CSP)).toBe("script-src 'self' 'nonce-abc'; font-src 'self'");
    }
    expect(apply("/robots.txt", { isWrappedHost: true }).has(CSP)).toBe(false);
  });

  it("only reports when the operator asks for it, and still limits who may frame the app", () => {
    const headers = apply("/", {
      reportOnly: true,
      frameAncestors: ["https://ha.example.com"],
      initial: { [CSP]: FROM_KIT },
    });
    expect(headers.get(`${CSP}-Report-Only`)).toBe(FROM_KIT);
    expect(headers.get(CSP)).toBe("frame-ancestors 'self' https://ha.example.com");

    const wrapped = apply("/0123456789abcdef", {
      isWrappedHost: true,
      reportOnly: true,
      initial: { [CSP]: FROM_KIT },
    });
    expect(wrapped.has(CSP)).toBe(false);
    expect(wrapped.has(`${CSP}-Report-Only`)).toBe(false);
  });

  it("is left alone where framing is allowed and where it is forbidden", () => {
    for (const [path, isShareHost] of [
      ["/clock/abc", false],
      ["/", true],
      ["/settings", false],
    ] as const) {
      expect(apply(path, { isShareHost, initial: { [CSP]: FROM_KIT } }).get(CSP)).toBe(FROM_KIT);
    }
  });

  it("is enforced by SvelteKit, with a nonce and a place to report to", async () => {
    (globalThis as { __SVELTEKIT_DEV__?: boolean }).__SVELTEKIT_DEV__ = false;
    const { Csp } = await import(
      // @ts-expect-error Kit publishes no declarations for its internal CSP module
      "../../../node_modules/@sveltejs/kit/src/runtime/server/page/csp.js"
    );
    const csp = new Csp({ reportOnly: {}, ...KIT_CSP }, { prerender: false });

    await csp.add_script("hydrate()");

    expect(csp.script_needs_nonce).toBe(true);
    expect(csp.report_only_provider.get_header()).toBe("");
    const nonce = `'nonce-${csp.nonce}'`;
    expect(csp.csp_provider.get_header().split("; ")).toEqual([
      `script-src 'self' 'wasm-unsafe-eval' ${nonce}`,
      "object-src 'none'",
      "base-uri 'self'",
      "connect-src 'self' https://raw.githubusercontent.com",
      "font-src 'self'",
      `report-uri ${CSP_REPORT_URI}`,
    ]);
  });
});

describe("CONTENT_SECURITY_POLICY_REPORT_ONLY", () => {
  it("is on only for the exact value true", async () => {
    const { variables } = await import("../../env");
    const parse = variables.CONTENT_SECURITY_POLICY_REPORT_ONLY.schema["~standard"].validate;

    for (const [value, on] of [
      [undefined, false],
      ["", false],
      ["false", false],
      ["1", false],
      ["TRUE", false],
      ["true", true],
    ] as const) {
      expect(await parse(value)).toEqual({ value: on });
    }
  });
});

describe("zod under the policy", () => {
  const APP = fileURLToPath(new URL("../../..", import.meta.url));

  /**
   * How often zod reaches for `Function`, which the policy refuses, in a document that runs
   * `setting` first.
   */
  function functionCalls(setting: string): number {
    const script = `
      ${setting}
      let calls = 0;
      const { Function } = globalThis;
      globalThis.Function = function (...args) { calls++; return Function(...args); };
      const { z } = await import("zod");
      if (z.object({ mills: z.number() }).parse({ mills: 1 }).mills !== 1) throw new Error("parse");
      console.log(calls);
    `;
    const args = ["--input-type=module", "--eval", script];
    return Number(execFileSync(process.execPath, args, { cwd: APP, encoding: "utf8" }));
  }

  it("is told by app.html to compile nothing", () => {
    const appHtml = readFileSync(new URL("../../app.html", import.meta.url), "utf8");
    const setting = appHtml.match(/globalThis\.__zod_globalConfig = .*;/)?.[0];

    expect(setting).toBeDefined();
    expect(functionCalls("")).toBeGreaterThan(0);
    expect(functionCalls(setting!)).toBe(0);
  });
});

describe("parseFrameAncestors", () => {
  it("reads host and scheme sources separated by spaces or commas", () => {
    expect(
      parseFrameAncestors(
        " https://ha.example.com:8123, http://192.168.1.5:8123  *.example.org https: "
      )
    ).toEqual([
      "https://ha.example.com:8123",
      "http://192.168.1.5:8123",
      "*.example.org",
      "https:",
    ]);
  });

  it("is empty when unset or blank", () => {
    expect(parseFrameAncestors(undefined)).toEqual([]);
    expect(parseFrameAncestors("  ")).toEqual([]);
  });

  it("drops anything that could add a keyword or another directive", () => {
    expect(
      parseFrameAncestors(
        "'none' https://ok.example.com;script-src https://a.example.com/x 'unsafe-inline'"
      )
    ).toEqual([]);
    expect(parseFrameAncestors("https://ok.example.com\r\nX-Evil: 1;").join(" ")).not.toMatch(
      /[\r\n;]/
    );
  });
});
