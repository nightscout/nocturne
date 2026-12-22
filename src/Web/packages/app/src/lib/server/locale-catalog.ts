import { readFileSync } from "node:fs";
import { LOCALE_CATALOGS_FILE } from "../../../locale-catalogs";
import { builtFile } from "./built-file";

let files: Record<string, string> | undefined;

function catalogFiles(): Record<string, string> {
  if (files) return files;
  const list = import.meta.env.DEV ? null : builtFile(`client/${LOCALE_CATALOGS_FILE}`);
  // eslint-disable-next-line security/detect-non-literal-fs-filename -- a fixed path of the build
  return (files = list ? JSON.parse(readFileSync(list, "utf8")) : {});
}

/**
 * The preload of a language's strings, or "" where the build lists none. The root layout imports
 * them by language, so Kit does not preload them, and the page went live a round trip later.
 */
export function catalogPreload(locale: string | undefined, listed = catalogFiles()): string {
  const file = locale === undefined ? undefined : listed[locale];
  return file === undefined ? "" : `<link href="/${file}" rel="modulepreload">`;
}
