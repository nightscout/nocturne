import { defineConfig, loadEnv, searchForWorkspaceRoot } from "vite";
import { sveltekit } from "@sveltejs/kit/vite";
import adapter from "@sveltejs/adapter-node";
import { vitePreprocess } from "@sveltejs/vite-plugin-svelte";
import commonjs from "vite-plugin-commonjs";
import lingo from "vite-plugin-lingo";
import tailwindcss from "@tailwindcss/vite";
import { setupBridge } from "@nocturne/bridge";
import { createRequire } from "node:module";
import { dirname } from "node:path";
import { fileURLToPath } from "node:url";
import { KIT_CSP } from "./src/lib/server/content-security-policy.ts";
import { CLIENT_CODE_SPLITTING, compileHints } from "./client-chunks.ts";
import { localeCatalogs } from "./locale-catalogs.ts";
import manifest from "./package.json" with { type: "json" };

// @resend/chat-sdk-adapter (via @nocturne/bot) renders email cards with React
// (react-email). It declares react/react-dom as transitive peers, so pnpm
// never co-locates React with the adapter in its store — a bundler or Node
// resolving `react` from the adapter's path can't find it. Pin React to the
// single hoisted copy (resolved at config-eval time, so it works the same on
// Windows and CI Linux) and bundle the adapter into the SSR output (see
// ssr.noExternal) so no unresolvable bare `react` import survives.
//
// Alias to the package *directories*, not their entry files: @rollup/plugin-alias
// matches at path boundaries, so `react-dom` -> <dir> also rewrites subpaths like
// `react-dom/server` -> <dir>/server (react-email needs that). Aliasing to a file
// would turn `react-dom/server` into `<dir>/index.js/server` (ENOTDIR).
//
// Resolve from @nocturne/bot, which declares react/react-dom: pnpm's global
// virtual store does not hoist them to where the app can see them.
const require = createRequire(createRequire(import.meta.url).resolve("@nocturne/bot/package.json"));
const workspaceDependencies = Object.entries(manifest.dependencies)
  .filter(([, version]) => version.startsWith("workspace:"))
  .map(([name]) => name);

const reactAliases = {
  react: dirname(require.resolve("react/package.json")),
  "react-dom": dirname(require.resolve("react-dom/package.json")),
};
import { wuchale } from "wuchale/vite";
import { privateDevCatalogue, WUCHALE_CONFIG_PATH } from "./wuchale.dev.js";

export default defineConfig(({ command, mode }) => {
  // Load env file based on `mode` in the current working directory.
  const env = loadEnv(mode, process.cwd(), "");

  return {
    assetsInclude: ["**/*.jpg", "**/*.png", "**/*.gif"],
    resolve: {
      alias: {
        ...reactAliases,
        // Every signed-in page names chat platforms, and the dev server does not build the bot.
        "@nocturne/bot/platform-names": fileURLToPath(
          new URL("../bot/src/platforms/display-names.ts", import.meta.url)
        ),
      },
      // Force a single copy of @internationalized/date and bits-ui into the
      // bundle. The app and @nocturne/ui resolve bits-ui 2.18.1 against
      // different peers (vite, typescript), so pnpm installs it twice. A date
      // that fails bits-ui's `instanceof CalendarDate` check makes the
      // RangeCalendar throw "Unknown date type" (reports filter, date pickers).
      // tailwind-variants is installed once per tailwindcss peer; tailwind-merge
      // is listed so a workspace pin drifting again still bundles one copy.
      // layerchart keys its chart context per copy, so a track from @nocturne/charts inside the
      // app's <Chart> (or the reverse) would read a fallback context from a second copy.
      dedupe: [
        "@internationalized/date",
        "bits-ui",
        "tailwind-merge",
        "tailwind-variants",
        "layerchart",
      ],
    },
    ssr: {
      // Bundle the Resend adapter (and its React deps) into the SSR output so
      // there is no bare `react` import left for Node to resolve from pnpm's
      // store path at prerender/runtime. Same reason for layerchart and its
      // @layerstack/* utilities: their dist emits bare `svelte` imports that
      // Node can't resolve from pnpm's isolated store, so bundle them for SSR.
      //
      // adapter-node marks every production dependency external unless it is named here, and the
      // runtime image installs none of the workspace packages, so those stay bundled as Vite
      // bundled linked packages before.
      noExternal: [
        ...workspaceDependencies,
        "@resend/chat-sdk-adapter",
        "layerchart",
        /^@layerstack\//,
      ],
    },
    optimizeDeps: {
      // sveltekit-search-params is only imported by the dashboard's
      // date-range-picker, so Vite doesn't discover it during startup crawl
      // and re-optimizes mid-navigation on first dashboard load — a multi-second
      // stall followed by a forced full reload. Pre-bundle it at server start.
      //
      // layerchart is the glucose chart's rendering library and only loads once
      // the dashboard mounts. Left to on-demand discovery it re-optimizes the
      // client graph mid-navigation on first dashboard load. Pre-bundle it (and
      // its transitive @layerstack/* utilities come with it) at server start.
      include: ["sveltekit-search-params", "layerchart"],
      // Icons are imported one file each (@lucide/svelte/icons/*), so every icon a
      // page first renders would be a new dep and force the same re-optimize and
      // reload. Served unbundled, each is one small module.
      exclude: ["@lucide/svelte"],
    },
    environments: {
      client: {
        build: {
          rolldownOptions: {
            output: { codeSplitting: CLIENT_CODE_SPLITTING },
          },
        },
      },
    },
    plugins: [
      tailwindcss(),
      sveltekit({
        preprocess: vitePreprocess(),
        compilerOptions: { experimental: { async: true } },
        adapter: adapter({ out: "build", precompress: true }),
        // Turns off SvelteKit's form origin check; csrfHandle in hooks.server.ts runs it instead.
        csrf: { trustedOrigins: ["*"] },
        // The dev server's HMR client needs inline scripts, eval and its own socket.
        ...(command === "serve" ? {} : { csp: KIT_CSP }),
        // Inlines the components' own small stylesheets, each otherwise a request that blocks painting.
        inlineStyleThreshold: 5120,
        experimental: { remoteFunctions: true },
        tracing: { server: true },
      }),
      commonjs(),
      lingo({
        route: "/_translations", // Route where editor UI is served
        localesDir: "../../locales", // Path to .po files
      }),
      privateDevCatalogue("app"),
      wuchale({ configPath: WUCHALE_CONFIG_PATH }),
      localeCatalogs(),
      compileHints(),
      // Custom plugin to integrate WebSocket bridge into Vite dev server
      {
        name: "websocket-bridge",
        configureServer(server) {
          const API_URL = env.PUBLIC_API_URL || env.NOCTURNE_API_URL || "http://localhost:5000";
          const SIGNALR_HUB_URL = `${API_URL}/hubs/data`;
          const SIGNALR_ALARM_HUB_URL = `${API_URL}/hubs/alarms`;
          const SIGNALR_CONFIG_HUB_URL = `${API_URL}/hubs/config`;
          const INSTANCE_KEY = env.INSTANCE_KEY || "";

          // Ensure the HTTP server is available before initializing the bridge
          if (!server.httpServer) {
            console.error("HTTP server not available, skipping WebSocket bridge initialization");
            return;
          }

          // Initialize WebSocket bridge with Vite's HTTP server
          setupBridge(server.httpServer, {
            signalr: {
              hubUrl: SIGNALR_HUB_URL,
              alarmHubUrl: SIGNALR_ALARM_HUB_URL,
              configHubUrl: SIGNALR_CONFIG_HUB_URL,
            },
            socketio: {
              cors: {
                origin: "*",
                methods: ["GET", "POST"],
                credentials: true,
              },
            },
            instanceKey: INSTANCE_KEY,
            baseDomain: env.BASE_DOMAIN || undefined,
          })
            .then((bridge) => {
              console.log("✓ WebSocket bridge initialized successfully");
              console.log(`  SignalR Hub: ${SIGNALR_HUB_URL}`);
              console.log(`  SignalR connected: ${bridge.isConnected()}`);
            })
            .catch((error) => {
              console.error("✗ Failed to initialize WebSocket bridge:", error);
              console.error("  Continuing without bridge - real-time features may not work");
            });
        },
      },
    ],
    build: {
      rollupOptions: {
        // Native modules from @nocturne/bot's Discord.js dependency chain
        // that cannot be bundled by Rollup
        external: ["zlib-sync"],
      },
    },
    server: {
      host: "0.0.0.0",
      port: parseInt(process.env.PORT || "5173", 10),
      allowedHosts: true,
      hmr: process.env.VITE_HMR_CLIENT_PORT
        ? {
            protocol: "wss",
            host: process.env.VITE_HMR_HOST || "localhost",
            clientPort: parseInt(process.env.VITE_HMR_CLIENT_PORT, 10),
          }
        : undefined,
      warmup: {
        clientFiles: [
          "./src/app.css",
          "./src/routes/+layout.svelte",
          "./src/routes/+layout.ts",
          "./src/routes/(authenticated)/+layout.svelte",
          "./src/routes/(authenticated)/+page.svelte",
        ],
        ssrFiles: [
          "./src/hooks.server.ts",
          "./src/routes/+layout.server.ts",
          "./src/routes/(authenticated)/+layout.server.ts",
          "./src/routes/(authenticated)/+page.server.ts",
        ],
      },
      watch: {
        // Wuchale rewrites its proxies and loaders, unchanged, on every extraction; seen by the
        // watcher, each rewrite is another SSR page reload. The compiled catalogues stay watched:
        // a new string reaches the page only through their change events.
        ignored: [
          "**/node_modules/**",
          "**/.git/**",
          "**/locales/.wuchale/*.proxy*.js",
          "**/locales/data.js",
          "**/locales/*.loader*.js",
        ],
        usePolling: false,
      },
      fs: {
        allow: [searchForWorkspaceRoot(process.cwd())],
        strict: false, // pnpm symlinks into its content-addressable store
      },
    },
  };
});
