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
 * The preload of a language's strings, or "" where the build lists none. The root layout's load
 * imports them by language, which Kit cannot see, so without this the browser asks for them only
 * once every other script has run.
 */
export function catalogPreload(locale: string, listed = catalogFiles()): string {
  const file = listed[locale];
  return file === undefined ? "" : `<link href="/${file}" rel="modulepreload">`;
}
