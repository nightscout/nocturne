import { describe, expect, it } from "vitest";
import { catalogLocale, localeCatalogs, LOCALE_CATALOGS_FILE } from "../../../locale-catalogs";
import { catalogPreload } from "./locale-catalog";

const FILES = { en: "_app/immutable/chunks/A.js" };

describe("catalogPreload", () => {
  it("preloads the language's catalog from the host's root", () => {
    expect(catalogPreload("en", FILES)).toBe(
      '<link href="/_app/immutable/chunks/A.js" rel="modulepreload">'
    );
  });

  it("adds nothing for a language the build does not list, or before one is resolved", () => {
    expect(catalogPreload("fr", FILES)).toBe("");
    expect(catalogPreload(undefined, FILES)).toBe("");
  });
});

describe("localeCatalogs", () => {
  it("reads the language from a compiled catalog's path on either platform", () => {
    expect(catalogLocale("/r/locales/.wuchale/main.0.zh.compiled.js")).toBe("zh");
    expect(catalogLocale("C:\\r\\locales\\.wuchale\\main.0.en.compiled.js")).toBe("en");
    expect(catalogLocale("/r/locales/.wuchale/main.0.manifest.js")).toBeUndefined();
  });

  const generate = (bundle: object) => {
    const emitted: { fileName: string; source: string }[] = [];
    const context = {
      emitFile: (file: { fileName: string; source: string }) => emitted.push(file),
      error: (message: string) => {
        throw new Error(message);
      },
    };
    const hook = localeCatalogs().generateBundle as unknown as (
      this: typeof context,
      options: object,
      bundle: object
    ) => void;
    hook.call(context, {}, bundle);
    return emitted;
  };

  it("lists each language's file", () => {
    const [file] = generate({
      a: {
        type: "chunk",
        fileName: "a.js",
        moduleIds: ["/r/locales/.wuchale/main.0.en.compiled.js"],
      },
      b: { type: "chunk", fileName: "b.js", moduleIds: ["/r/src/other.ts"] },
      c: { type: "asset", fileName: "c.css" },
    });
    expect(file.fileName).toBe(LOCALE_CATALOGS_FILE);
    expect(JSON.parse(file.source)).toEqual({ en: "a.js" });
  });

  it("fails a build in which it finds no catalog", () => {
    expect(() => generate({})).toThrow("no string catalog");
  });
});
