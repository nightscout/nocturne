import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, join } from "node:path";
import { describe, expect, it, vi } from "vitest";

vi.mock("$app/env", () => ({ browser: false, dev: false }));
vi.mock("$app/state", () => ({}));
vi.mock("mode-watcher", () => ({
  setMode: vi.fn(),
  mode: { current: "light" },
  userPrefersMode: { current: "system" },
}));

const { DARK_ONLY_COLOR_THEMES, THEME_ROOT_CLASS } = await import("./appearance-store.svelte.js");

const STYLES = join(
  dirname(createRequire(import.meta.url).resolve("@nocturne/ui/theme.css")),
  "styles"
);

/** The selector lists and bodies of a stylesheet's flat rules. */
function rulesOf(css: string): { selectors: string[]; body: string }[] {
  return [...css.replace(/\/\*[\s\S]*?\*\//g, "").matchAll(/([^{}@]+)\{([^{}]*)\}/g)].map(
    (match) => ({
      selectors: match[1].split(",").map((selector) => selector.trim()),
      body: match[2],
    })
  );
}

describe("the colour themes that are dark by themselves", () => {
  const themed = Object.entries(THEME_ROOT_CLASS).flatMap(([theme, className]) =>
    className ? [[theme, className] as const] : []
  );

  it.each(themed)("declares %s as the stylesheet of %s does", (theme, className) => {
    const rules = rulesOf(readFileSync(join(STYLES, `${className}.css`), "utf8"));
    const root = `:root.${className}`;
    const darkWithoutBlock = rules.some(
      (rule) => rule.selectors.includes(root) && /color-scheme:\s*dark/.test(rule.body)
    );
    const lightBlock = rules.some(
      (rule) => rule.selectors.includes(root) && !/color-scheme:\s*dark/.test(rule.body)
    );

    expect(DARK_ONLY_COLOR_THEMES.some((dark) => dark === theme)).toBe(darkWithoutBlock);
    expect(darkWithoutBlock).toBe(!lightBlock);
  });

  it.each(DARK_ONLY_COLOR_THEMES)(
    "makes %s dark over the inline light scheme mode-watcher writes",
    (theme) => {
      const root = `:root.${THEME_ROOT_CLASS[theme]}`;
      const rules = rulesOf(readFileSync(join(STYLES, `${THEME_ROOT_CLASS[theme]}.css`), "utf8"));
      expect(
        rules.some(
          (rule) =>
            rule.selectors.includes(root) && /color-scheme:\s*dark\s*!important/.test(rule.body)
        )
      ).toBe(true);
    }
  );
});
