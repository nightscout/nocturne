import type { Plugin } from "vite";

/** Where the client build lists its string catalogs: each language's file, by the language's code. */
export const LOCALE_CATALOGS_FILE = "_app/locale-catalogs.json";

const CATALOG = /\/locales\/\.wuchale\/main\.0\.([\w-]+)\.compiled\.js$/;

export function catalogLocale(moduleId: string): string | undefined {
  return CATALOG.exec(moduleId.replaceAll("\\", "/"))?.[1];
}

/** Writes {@link LOCALE_CATALOGS_FILE}, from which the server preloads the viewer's catalog. */
export function localeCatalogs(): Plugin {
  return {
    name: "nocturne-locale-catalogs",
    apply: "build",
    applyToEnvironment: (environment) => environment.name === "client",
    generateBundle(_options, bundle) {
      const files: Record<string, string> = {};
      for (const chunk of Object.values(bundle)) {
        if (chunk.type !== "chunk") continue;
        for (const id of chunk.moduleIds) {
          const locale = catalogLocale(id);
          if (locale !== undefined) files[locale] = chunk.fileName;
        }
      }
      if (Object.keys(files).length === 0) this.error("the client build has no string catalog");
      this.emitFile({
        type: "asset",
        fileName: LOCALE_CATALOGS_FILE,
        source: JSON.stringify(files),
      });
    },
  };
}
