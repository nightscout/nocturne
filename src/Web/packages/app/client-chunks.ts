import type { Plugin, Rolldown } from "vite";

/**
 * Has Chromium compile a file's functions on a background thread as it downloads. Left out, each is
 * compiled on the main thread when hydration first calls it, which on a slow phone is a large part
 * of the time a page takes no input. Browsers that do not know it read a comment.
 * https://v8.dev/blog/explicit-compile-hints
 */
const COMPILE_HINT = "//# allFunctionsCalledOnLoad\n";

/**
 * Puts {@link COMPILE_HINT} at the top of every script of the client build. V8 reads it only ahead
 * of all code, and Vite adds a line of its own above the bundler's banners, so this runs after
 * Vite's plugins, and the check after everything fails a build in which something still got above
 * it.
 */
export function compileHints(): Plugin {
  const scripts = (bundle: Rolldown.OutputBundle) =>
    Object.values(bundle).filter((file) => file.type === "chunk");
  return {
    name: "nocturne-compile-hints",
    apply: "build",
    enforce: "post",
    applyToEnvironment: (environment) => environment.name === "client",
    generateBundle: {
      order: "post",
      handler(_options, bundle) {
        for (const script of scripts(bundle)) script.code = COMPILE_HINT + script.code;
      },
    },
    writeBundle(_options, bundle) {
      const without = scripts(bundle).find(({ code }) => !code.startsWith(COMPILE_HINT));
      if (without) this.error(`${without.fileName} does not start with the compile hint`);
    },
  };
}

// The lookahead takes the last node_modules in the path, the package the module itself belongs to.
const FRAMEWORK =
  /\/node_modules\/(?:svelte|runed|svelte-toolbelt|clsx|esm-env|devalue|tailwind-merge|tailwind-variants)\/(?!.*\/node_modules\/)/;
const ICONS = /\/node_modules\/@lucide\/svelte\/(?!.*\/node_modules\/)/;
const REMOTE_FUNCTIONS = /\/packages\/app\/src\/lib\/api\/.*\.remote\.ts$/;

/**
 * Modules nearly every page loads, or too small to be worth a request each, gathered into one file
 * per kind. Left to itself the bundler gives each set of pages that shares a module its own file,
 * which for the dashboard was over a hundred files of one icon, and each file a CDN edge does not
 * hold costs a trip to the origin.
 *
 * A group is downloaded whole by any page that uses one module of it, so only add one whose modules
 * most pages use or whose unused rest is small. In particular do not merge by size
 * (`entriesAwareMergeThreshold`): it folds code that is loaded on demand into files every page
 * loads.
 */
const GROUPS: { name: string; test: RegExp; priority: number }[] = [
  { name: "framework", test: FRAMEWORK, priority: 3 },
  { name: "icons", test: ICONS, priority: 2 },
  { name: "remote-functions", test: REMOTE_FUNCTIONS, priority: 1 },
];

export const CLIENT_CODE_SPLITTING = {
  groups: GROUPS.map(({ test, ...group }) => ({
    ...group,
    test: (id: string) => test.test(id.replaceAll("\\", "/")),
  })),
} satisfies Rolldown.CodeSplittingOptions;
