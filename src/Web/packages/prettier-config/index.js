import * as svelte from "prettier-plugin-svelte";
import * as jsdoc from "prettier-plugin-jsdoc";

export default {
  printWidth: 100,
  tabWidth: 2,
  useTabs: false,
  semi: true,
  trailingComma: "es5",
  bracketSpacing: true,
  htmlWhitespaceSensitivity: "css",
  arrowParens: "always",
  endOfLine: "lf",
  jsdocCapitalizeDescription: false,
  plugins: [svelte, jsdoc],
  overrides: [{ files: "*.svelte", options: { parser: "svelte" } }],
};
