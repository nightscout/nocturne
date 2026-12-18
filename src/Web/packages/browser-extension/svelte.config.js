import { relative, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { vitePreprocess } from "@sveltejs/vite-plugin-svelte";

const here = fileURLToPath(new URL(".", import.meta.url));
const workspace = resolve(here, "../..");

export default {
  preprocess: vitePreprocess(),
  compilerOptions: {
    runes: true,
    // Builds each component's DOM node by node instead of parsing an HTML template through
    // innerHTML, which addons.mozilla.org's review flags.
    fragments: "tree",
    // Scoped class names hash the component's path inside the workspace, not on this machine, so
    // a reviewer's rebuild of the source package gives the same files.
    cssHash: ({ hash, css, filename }) =>
      `svelte-${hash(filename ? relative(workspace, resolve(here, filename)).replaceAll("\\", "/") : css)}`,
  },
};
