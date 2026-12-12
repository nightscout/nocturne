/* eslint-disable security/detect-non-literal-fs-filename -- every path is fixed relative to this file */
import { readdirSync, readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { svelte } from "@sveltejs/vite-plugin-svelte";
import tailwindcss from "@tailwindcss/vite";
import type { Plugin } from "vite";
import { defineConfig } from "vitest/config";
import { ICON_SIZES, manifest } from "./manifest";
import type { Target } from "./src/lib/target";

const here = (path: string) =>
  fileURLToPath(new URL(path, import.meta.url)).replaceAll("\\", "/");

/** Writes the target's manifest.json, the icons and the theme's fonts (which it loads from `/fonts/`) into the build. */
function extensionManifest(target: Target): Plugin {
  const pkg: unknown = JSON.parse(readFileSync(here("package.json"), "utf8"));
  const version =
    typeof pkg === "object" &&
    pkg &&
    "version" in pkg &&
    typeof pkg.version === "string"
      ? pkg.version
      : "0.0.0";
  return {
    name: "extension-manifest",
    generateBundle() {
      this.emitFile({
        type: "asset",
        fileName: "manifest.json",
        source: JSON.stringify(manifest(target, version), null, 2),
      });
      for (const size of ICON_SIZES) {
        const fileName = `icons/icon-${size}.png`;
        this.emitFile({
          type: "asset",
          fileName,
          source: readFileSync(here(`static/${fileName}`)),
        });
      }
      for (const font of readdirSync(here("../app/static/fonts"))) {
        this.emitFile({
          type: "asset",
          fileName: `fonts/${font}`,
          source: readFileSync(here(`../app/static/fonts/${font}`)),
        });
      }
    },
  };
}

/** `vite build --mode firefox` builds for Firefox; any other mode builds for Chrome. */
function targetOf(mode: string): Target {
  return mode === "firefox" ? "firefox" : "chrome";
}

export default defineConfig(({ mode }) => {
  const target = targetOf(mode);
  return {
    // Extension pages load from chrome-extension:// or moz-extension://, so asset URLs stay relative.
    base: "./",
    define: { __TARGET__: JSON.stringify(target) },
    plugins: [tailwindcss(), svelte(), extensionManifest(target)],
    resolve: {
      dedupe: ["svelte"],
      alias: [
        // The app components this package renders read SvelteKit's modules; outside SvelteKit these
        // stand in for them (src/lib/sveltekit/ says what each answers).
        { find: "$app/env", replacement: here("src/lib/sveltekit/app-env.ts") },
        {
          find: "$app/paths",
          replacement: here("src/lib/sveltekit/app-paths.ts"),
        },
        {
          find: "$app/state",
          replacement: here("src/lib/sveltekit/app-state.svelte.ts"),
        },
      ],
    },
    build: {
      outDir: `dist/${target}`,
      emptyOutDir: true,
      target: target === "firefox" ? "firefox140" : "chrome120",
      // Extension pages forbid inline script, and the service worker has no document to preload into.
      modulePreload: false,
      rollupOptions: {
        input: {
          popup: here("popup.html"),
          options: here("options.html"),
          background: here("src/background/index.ts"),
        },
        output: {
          // The manifest names the service worker by a fixed path.
          entryFileNames: (chunk) =>
            chunk.name === "background"
              ? "background.js"
              : "assets/[name]-[hash].js",
        },
      },
    },
    test: {
      include: ["src/**/*.test.ts"],
      environment: "node",
    },
  };
});
