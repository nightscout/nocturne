import { fileURLToPath } from "node:url";
import { svelte, vitePreprocess } from "@sveltejs/vite-plugin-svelte";
import { playwright } from "@vitest/browser-playwright";
import tailwindcss from "@tailwindcss/vite";
import { defineConfig } from "vitest/config";
import { exclude } from "./coverage-sources.js";
import { hungRun } from "./tools/hung-run.js";
import { awaitingFrameName } from "./tools/named-frame.js";

// Vite retries a busy port but rethrows EACCES, which Windows answers for a port in a range it
// excludes, so a local run can name a port it knows is free (scripts/test-gate.sh does).
const browserApiPort = Number.parseInt(process.env.VITEST_BROWSER_API_PORT ?? "", 10);

export default defineConfig({
  plugins: [
    svelte({ preprocess: vitePreprocess(), compilerOptions: { experimental: { async: true } } }),
    tailwindcss(),
    hungRun(),
  ],
  resolve: { dedupe: ["svelte", "@internationalized/date", "bits-ui"] },
  // pnpm 11's global links store lives outside the workspace root, so vite's strict fs
  // allow-list blocks serving vitest-browser-svelte to the browser runner.
  server: { fs: { strict: false } },
  // runed/kit imports `$app/*`, which esbuild's dep pre-bundler can't resolve —
  // the stubs below are vitest aliases, applied only in vite's own pipeline.
  // `entries` makes the dep optimizer crawl every test file before the run. Left to discover deps
  // as files load, it re-bundles mid-run and reloads the browser, and a test file whose import was
  // in flight then fails with "Failed to fetch dynamically imported module". Each
  // @lucide/svelte/icons/* path is its own dep, so it is excluded rather than pre-bundled. The crawl
  // also reaches the report image renderer behind its remote function, whose canvas is a native
  // Node addon the bundler cannot load; the tests mock that remote function.
  optimizeDeps: {
    // A test of the portal's setup guide loads osaid-compatibility-matrix, which the crawl misses, so
    // it would be bundled mid-run.
    exclude: [
      "runed/kit",
      "sveltekit-search-params",
      "@lucide/svelte",
      "@napi-rs/canvas",
      "osaid-compatibility-matrix",
    ],
    // The crawl does not go on into another package, so the editor's own packages start from it.
    entries: ["src/**/*.svelte.test.ts", "../cms/src/lib/components/edra/editor.ts"],
  },
  test: {
    include: ["src/**/*.svelte.test.ts"],
    setupFiles: ["vitest-browser-svelte", "./vitest.browser.setup.ts"],
    // Two pages finish as fast as the default one-per-core here; the Vite server is the bottleneck.
    maxWorkers: 2,
    // Off unless asked for (`--coverage`); CI collects it on main for the coverage trend. No `include`:
    // only files the browser loaded are reported, since the unit suite's report already lists every
    // source file (untested ones at zero) and instrumenting the rest here doubles time and memory.
    coverage: {
      provider: "v8",
      // @nocturne/ui sits outside this package; its sources count toward the app components that mount them.
      allowExternal: true,
      reporter: ["text-summary", "json-summary", "cobertura"],
      reportsDirectory: "coverage/browser",
      exclude: [...exclude, "**/node_modules/**", "**/.svelte-kit/**", "**/vendor/**"],
      // A shard with a failing test still writes its report, so main's merged figure stays whole.
      reportOnFailure: true,
    },
    browser: {
      enabled: true,
      provider: awaitingFrameName(playwright()),
      // Always headless: the default follows process.env.CI and opens a visible window locally.
      headless: true,
      // Text and names match by substring, ignoring case; from Vitest 5 the default is the exact string.
      locators: { exact: false },
      instances: [{ browser: "chromium" }],
      ...(Number.isInteger(browserApiPort) ? { api: { port: browserApiPort } } : {}),
    },
    alias: {
      // The bot publishes built output; reading the source needs no build.
      "@nocturne/bot/platform-names": fileURLToPath(
        new URL("../bot/src/platforms/display-names.ts", import.meta.url)
      ),
      // Before `$app/env`, which would otherwise match them as a prefix.
      "$app/env/private": fileURLToPath(
        new URL("./src/lib/test-stubs/app-env-vars.ts", import.meta.url)
      ),
      "$app/env/public": fileURLToPath(
        new URL("./src/lib/test-stubs/app-env-vars.ts", import.meta.url)
      ),
      "$app/env": fileURLToPath(
        new URL("./src/lib/test-stubs/app-environment.ts", import.meta.url)
      ),
      "$app/navigation": fileURLToPath(
        new URL("./src/lib/test-stubs/app-navigation.ts", import.meta.url)
      ),
      // Before `$app/paths`, for the test that runs Kit's own router.
      "$app/paths/internal/client": fileURLToPath(
        new URL(
          "./node_modules/@sveltejs/kit/src/runtime/app/paths/internal/client.js",
          import.meta.url
        )
      ),
      "$app/paths": fileURLToPath(new URL("./src/lib/test-stubs/app-paths.ts", import.meta.url)),
      "$app/server": fileURLToPath(new URL("./src/lib/test-stubs/app-server.ts", import.meta.url)),
      "$app/state": fileURLToPath(new URL("./src/lib/test-stubs/app-state.ts", import.meta.url)),
      // Before `@sveltejs/kit`, which would otherwise match it as a prefix and point it into the
      // stub. The param matchers (src/params) are real code the client imports.
      "@sveltejs/kit/params": fileURLToPath(import.meta.resolve("@sveltejs/kit/params")),
      // What Kit's own client code imports, for the tests that run it.
      "@sveltejs/kit/internal": fileURLToPath(import.meta.resolve("@sveltejs/kit/internal")),
      "@sveltejs/kit": fileURLToPath(new URL("./src/lib/test-stubs/sveltekit.ts", import.meta.url)),
    },
  },
});
