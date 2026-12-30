import { svelte } from "@sveltejs/vite-plugin-svelte";
import { defineConfig } from "vitest/config";

// Deliberately not the SvelteKit plugin: these suites cover plain modules and components that import
// nothing of Kit's. The alert simulator's adapter imports app modules, and with them the generated
// API client, which CI generates first.
// `svelte-kit sync` still has to run first — the package tsconfig extends `$app/tsconfig`, which it writes.
export default defineConfig({
  plugins: [svelte()],
  test: {
    projects: [
      {
        extends: true,
        test: {
          name: "node",
          environment: "node",
          include: ["src/**/*.test.ts"],
          exclude: ["src/**/*.dom.svelte.test.ts"],
          // TypeScript source, which Node does not load from node_modules.
          server: { deps: { inline: ["osaid-compatibility-matrix"] } },
        },
      },
      {
        extends: true,
        // Svelte's client build, which Node's own conditions do not pick, mounts a component.
        resolve: { conditions: ["browser"] },
        test: {
          name: "dom",
          environment: "happy-dom",
          include: ["src/**/*.dom.svelte.test.ts"],
          server: { deps: { inline: [/svelte/, /bits-ui/] } },
        },
      },
    ],
    // Off unless asked for (`--coverage`); CI collects it for the PR coverage report.
    coverage: {
      provider: "v8",
      reporter: ["text-summary", "json-summary", "cobertura"],
      reportsDirectory: "coverage",
      include: ["src/**/*.{ts,js}"],
      exclude: ["src/**/*.test.ts", "src/**/*.test.svelte", "src/**/test-stubs/**", "**/*.d.ts"],
    },
  },
});
