/* eslint-disable security/detect-non-literal-fs-filename -- every path is under the app package directory */
import { existsSync, readdirSync, readFileSync, statSync } from "node:fs";
import { builtinModules, findPackageJSON } from "node:module";
import { dirname, join, relative } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));

const staticImport =
  /^[ \t]*(?:import|export)\s+[^"';(]*?\bfrom\s*["']([^"'\s]+)["']|^[ \t]*import\s*["']([^"'\s]+)["']/gm;
const dynamicImport = /\bimport\(\s*["']([^"'\s]+)["']\s*\)/g;
const requireCall = /\b(?:__)?require\(\s*["']([^"'\s]+)["']\s*\)/g;

/**
 * @param {string} rest the code after an `import(...)` call
 * @returns {boolean} whether the call is directly followed by `.catch(`, a `.then(...)` allowed
 */
function handlesRejection(rest) {
  let at = 0;
  if (rest.startsWith(".then(")) {
    let depth = 0;
    for (at = ".then".length; at < rest.length; at++) {
      if (rest[at] === "(") depth++;
      if (rest[at] === ")" && --depth === 0) break;
    }
    at++;
  }
  return rest.startsWith(".catch(", at);
}

/**
 * The source without its comments, and the ranges of its `try` blocks. Strings are skipped, so a
 * `//` in a URL is code, not a comment. A line stays a line. The scan restarts on each line, so a
 * template literal or a regular expression that holds a quote and spans or ends a line can leave a
 * comment in it unstripped, which reads as an import only if it is written as one. A brace in a
 * regular expression or a multi-line template literal is counted, so a `try` block can read as
 * unclosed; it then makes nothing optional, and a misread fails as a missing package.
 *
 * @param {string} source
 * @returns {{ code: string; tries: [number, number][] }}
 */
function scan(source) {
  const parts = [];
  let length = 0;
  let tail = "";
  const emit = (text) => {
    parts.push(text);
    length += text.length;
    tail = (tail + text).slice(-16);
  };
  let inBlock = false;
  const open = [];
  const tries = [];
  for (const line of source.split("\n")) {
    let quote = "";
    for (let index = 0; index < line.length; index++) {
      const char = line[index];
      if (inBlock) {
        if (char === "*" && line[index + 1] === "/") {
          inBlock = false;
          index++;
        }
      } else if (quote) {
        if (char === "\\") emit(char + (line[++index] ?? ""));
        else {
          emit(char);
          if (char === quote) quote = "";
        }
      } else if (char === "/" && line[index + 1] === "/") {
        break;
      } else if (char === "/" && line[index + 1] === "*") {
        inBlock = true;
        index++;
      } else {
        if (char === '"' || char === "'" || char === "`") quote = char;
        if (char === "{") open.push({ isTry: /\btry\s*$/.test(tail), start: length });
        if (char === "}") {
          const block = open.pop();
          if (block?.isTry) tries.push([block.start, length]);
        }
        emit(char);
      }
    }
    emit("\n");
  }
  return { code: parts.join(""), tries };
}

/**
 * The bare module specifiers a JavaScript source needs: a package name or a package subpath, which
 * Node looks up in node_modules. Relative paths, absolute paths, URLs, package `imports` aliases
 * and Node's own modules are not bare. An import or `require` inside a `try` block, and a dynamic
 * import that is directly followed by `.catch(` (a `.then(...)` chain allowed between), is optional
 * and is left out. A `require` is read too, since bundled CommonJS code reaches its externals
 * through one.
 *
 * @param {string} source
 * @returns {Set<string>}
 */
export function bareSpecifiers(source) {
  const { code, tries } = scan(source);
  const found = new Set();
  const calls = [dynamicImport, requireCall].flatMap((pattern) => [...code.matchAll(pattern)]);
  const optional = calls.filter(
    (call) =>
      tries.some(([start, end]) => call.index > start && call.index < end) ||
      (call[0].startsWith("import") &&
        handlesRejection(
          code.slice(call.index + call[0].length, call.index + call[0].length + 4000)
        ))
  );
  for (const match of [...code.matchAll(staticImport), ...calls]) {
    const name = match[1] ?? match[2];
    const isBare =
      !/^(\.|\/|#|[a-z][a-z0-9+.-]*:)/i.test(name) && !builtinModules.includes(name.split("/")[0]);
    if (isBare && !optional.includes(match)) found.add(name);
  }
  return found;
}

/**
 * @param {string} path a file or a directory
 * @returns {string[]} every .js and .mjs file at or under it
 */
function scripts(path) {
  if (!existsSync(path)) return [];
  if (!statSync(path).isDirectory()) return /\.m?js$/.test(path) ? [path] : [];
  return readdirSync(path).flatMap((name) => scripts(join(path, name)));
}

/**
 * The server build, the modules next to it and the bridge, whose dist server.js imports. The
 * browser assets under build/client are not imported by the server.
 *
 * @param {string} root the app package directory
 * @returns {string[]}
 */
function serverFiles(root) {
  return [
    ...readdirSync(join(root, "build"))
      .filter((name) => name !== "client" && name !== "prerendered")
      .flatMap((name) => scripts(join(root, "build", name))),
    ...readdirSync(root)
      .filter((name) => /^server.*\.js$/.test(name))
      .map((name) => join(root, name)),
    ...scripts(join(root, "../bridge/dist")),
  ];
}

/**
 * @param {string} file
 * @returns {{ path: string; declared: Set<string> }} the nearest package.json above the file
 */
function manifestAbove(file) {
  let directory = dirname(file);
  while (!existsSync(join(directory, "package.json"))) {
    if (dirname(directory) === directory) throw new Error(`No package.json above ${file}`);
    directory = dirname(directory);
  }
  const path = join(directory, "package.json");
  const manifest = JSON.parse(readFileSync(path, "utf8"));
  const declared = new Set(
    ["dependencies", "optionalDependencies", "peerDependencies"].flatMap((field) =>
      Object.keys(manifest[field] ?? {})
    )
  );
  return { path, declared };
}

/**
 * @param {string} specifier
 * @returns {string} the package a specifier names
 */
function packageName(specifier) {
  const [first, second] = specifier.split("/");
  return first.startsWith("@") ? `${first}/${second}` : first;
}

/**
 * Throws when a module a server file imports is not a dependency its own package declares, or is
 * not installed where Node looks for it from that file. A package that only the workspace root or
 * another package's hoisting provides is named, since the image's production install may not carry
 * it. It looks the package up without loading it, so no module runs.
 *
 * @param {string} [root] the app package directory
 */
export function assertServerImportsResolve(root = here) {
  const failures = [];
  for (const file of serverFiles(root)) {
    const { path, declared } = manifestAbove(file);
    for (const name of bareSpecifiers(readFileSync(file, "utf8"))) {
      const where = `${name} (imported by ${relative(root, file).replaceAll("\\", "/")})`;
      if (!declared.has(packageName(name))) {
        failures.push(`${where}: not declared in ${relative(root, path).replaceAll("\\", "/")}`);
        continue;
      }
      try {
        findPackageJSON(name, pathToFileURL(file));
      } catch (error) {
        failures.push(`${where}: ${error.code}`);
      }
    }
  }
  if (failures.length > 0)
    throw new Error(
      `The server imports modules the install does not hold:\n${failures.join("\n")}`
    );
}
