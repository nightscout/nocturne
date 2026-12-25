import { defineConfig } from "@playwright/test";
import base from "./playwright.config.ts";

// First-run setup exists once per instance, so its spec runs alone, before the other suites seed
// their sites. Its own output folders: the web run empties the shared ones when it starts.
const html = ["html", { open: "never", outputFolder: "playwright-report-setup" }] as const;

export default defineConfig({
  ...base,
  testDir: "src/setup",
  globalSetup: "./src/setup/global-setup.ts",
  outputDir: "test-results-setup",
  reporter: process.env.CI ? [["github"], html] : [["list"], html],
});
