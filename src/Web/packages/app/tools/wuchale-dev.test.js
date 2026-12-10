import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { afterEach, describe, expect, it } from "vitest";
import { DEV_LOCALES_DIR_ENV, privateDevCatalogue } from "../wuchale.dev.js";

const app = dirname(fileURLToPath(new URL("../package.json", import.meta.url)));
const shared = resolve(app, "../../locales");
const privateDir = join(shared, ".dev", "app");
const importer = join(app, "src", "hooks.server.ts");

const SPECIFIERS = {
  "a relative path": "../../../locales/main.loader.server.svelte.js",
  "the workspace package":
    "@nocturne/translations/main.loader.server.svelte.js",
};

/**
 * What Vite's resolver does for these two forms: both end at the file in the
 * shared directory.
 */
const resolveLikeVite = async (source) => ({
  id: source.startsWith("@nocturne/translations/")
    ? join(shared, source.slice("@nocturne/translations/".length))
    : resolve(dirname(importer), source),
});

const saved = process.env[DEV_LOCALES_DIR_ENV];

afterEach(() => {
  if (saved === undefined) delete process.env[DEV_LOCALES_DIR_ENV];
  else process.env[DEV_LOCALES_DIR_ENV] = saved;
});

function pluginFor(config) {
  const plugin = privateDevCatalogue("app");
  plugin.config({}, config);
  return (source, from = importer) =>
    plugin.resolveId.call({ resolve: resolveLikeVite }, source, from, {});
}

describe("privateDevCatalogue", () => {
  it.each(Object.entries(SPECIFIERS))(
    "serves the dev server's own loader for %s",
    async (_form, source) => {
      const resolveId = pluginFor({ command: "serve", isPreview: false });

      const id = await resolveId(source);

      expect(id.replaceAll("\\", "/")).toBe(
        join(privateDir, "main.loader.server.svelte.js").replaceAll("\\", "/")
      );
    }
  );

  it.each(Object.entries(SPECIFIERS))(
    "leaves %s alone in a build",
    async (_form, source) => {
      const resolveId = pluginFor({ command: "build", isPreview: false });

      expect(await resolveId(source)).toBeNull();
    }
  );

  it("leaves a preview alone", async () => {
    const resolveId = pluginFor({ command: "serve", isPreview: true });

    expect(await resolveId(SPECIFIERS["the workspace package"])).toBeNull();
  });

  it("leaves a file of the package under the shared directory alone", async () => {
    const resolveId = pluginFor({ command: "serve", isPreview: false });

    expect(
      await resolveId("@nocturne/translations/.wuchale/main.0.manifest.js")
    ).toBeNull();
  });

  it("leaves an unrelated import alone", async () => {
    const resolveId = pluginFor({ command: "serve", isPreview: false });

    expect(await resolveId("./other.js")).toBeNull();
  });
});
