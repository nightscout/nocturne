// The app's sources its coverage measures and leaves out. vitest.config.ts reports every included
// file; vitest.browser.config.ts reports those the browser loaded; and
// .github/scripts/coverage-report.mjs counts a pull request's changes to them as not measured.
export const include = ["src/**/*.{ts,js,svelte}"];
export const exclude = [
  "src/**/*.test.ts",
  "src/**/*.test.svelte",
  "src/**/test-stubs/**",
  "src/lib/api/generated/**",
  "src/**/*.generated.*",
  "**/*.d.ts",
];
