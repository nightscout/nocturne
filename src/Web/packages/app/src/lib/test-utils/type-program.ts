import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import ts from "typescript";

/**
 * Programs with a type checker over the app's sources, for the guards that ask what a name or a
 * module specifier resolves to rather than how it is spelt. A program holds only the app's own
 * sources under `src`: a package, an ambient module such as `$app/server`, a declaration file and a
 * `.svelte` component stay outside it, and a name imported from one is followed no further than its
 * import. Specifiers resolve with the app's `tsconfig.json` and its `package.json` imports, as the
 * type check resolves them.
 */

const APP = fileURLToPath(new URL("../../..", import.meta.url));
const SRC = normal(join(APP, "src"));
const OPTIONS = ts.parseJsonConfigFileContent(
  ts.readConfigFile(join(APP, "tsconfig.json"), ts.sys.readFile).config,
  ts.sys,
  APP
).options;

/** A file a program is built over, read from disk unless `text` is given. */
export interface ProgramFile {
  path: string;
  text?: string;
}

/** The module and export a name is imported as, at the last step that stays inside the program. */
export interface ImportedName {
  module: string;
  name: string;
}

export interface TypeProgram {
  checker: ts.TypeChecker;
  /** The program's file at `path`. Throws when the program does not hold it. */
  file(path: string): ts.SourceFile;
  /**
   * The file a module specifier names: an import's, or a reference's the program was built with.
   * Null for a module outside the program. Throws, naming the specifier, for a module of the app
   * that does not resolve: a relative or `#` specifier that names no file, a `.svelte` component
   * aside.
   */
  moduleOf(specifier: ts.StringLiteralLike): ts.SourceFile | null;
  /**
   * The file an `import("...")` call names, awaited or in parentheses, as `moduleOf` reads it. Null
   * for any other node, and for a call whose module is outside the program or not a literal.
   */
  dynamicImportOf(node: ts.Node): ts.SourceFile | null;
  /**
   * The declarations a name binds to, through imports, aliases and re-exports. Null for a name that
   * binds to nothing in the program: undeclared, or imported from outside it. Throws, naming the
   * import, when the name is imported from a module of the app that lacks it or does not resolve.
   */
  declarationsOf(name: ts.Identifier): readonly ts.Declaration[] | null;
  /** The exports of a module that resolve in the program, each as its declarations. */
  exportsOf(module: ts.SourceFile): ReadonlyMap<string, readonly ts.Declaration[]>;
  /**
   * The module outside the program and the export a name is imported as there, through aliases and
   * re-exports inside it. Null for a name declared in the program, or not imported.
   */
  importOf(name: ts.Identifier): ImportedName | null;
}

/** The string literals of a file that name a module outside import syntax, as `vi.mock("...")`. */
export type References = (file: ts.SourceFile) => readonly ts.StringLiteralLike[];

function normal(path: string): string {
  return resolve(path).replaceAll("\\", "/");
}

const parsed = new Map<string, ts.SourceFile>();
const programs = new WeakMap<References, Map<string, TypeProgram>>();
const NO_REFERENCES: References = () => [];
const OUTSIDE = Symbol();

/** A relative or `#` specifier names a module of the app; a `.svelte` component has no types. */
const isAppSpecifier = (specifier: string) =>
  /^[.#]/.test(specifier) && !specifier.endsWith(".svelte");

function nodeLine(node: ts.Node): string {
  const file = node.getSourceFile();
  const { line } = file.getLineAndCharacterOfPosition(node.getStart(file));
  return `${file.fileName}:${line + 1}`;
}

/**
 * One program over `files` and the app's sources they reach, built once per process for the same
 * files and `references`. A module a reference of one of `files` names is in it too, imported or
 * not. A file on disk is parsed once per process, whichever programs hold it.
 */
export function typeProgram(
  files: readonly ProgramFile[],
  references: References = NO_REFERENCES
): TypeProgram {
  const key = JSON.stringify(files.map(({ path, text }) => [normal(path), text ?? null]));
  const cached = programs.get(references)?.get(key);
  if (cached) return cached;
  const built = build(files, references);
  programs.set(references, (programs.get(references) ?? new Map()).set(key, built));
  return built;
}

function build(files: readonly ProgramFile[], references: References): TypeProgram {
  const texts = new Map(
    files.flatMap(({ path, text }) => (text === undefined ? [] : [[normal(path), text]]))
  );
  const given = new Map<string, ts.SourceFile>();
  const resolved = new Map<ts.StringLiteralLike, string | typeof OUTSIDE | undefined>();
  const compilerHost = ts.createCompilerHost(OPTIONS);
  const resolutions = ts.createModuleResolutionCache(
    APP,
    compilerHost.getCanonicalFileName,
    OPTIONS
  );

  const isServed = (path: string) =>
    texts.has(path) || (path.startsWith(`${SRC}/`) && !path.endsWith(".d.ts"));

  const sourceOf = (
    path: string,
    version: ts.ScriptTarget | ts.CreateSourceFileOptions
  ): ts.SourceFile | undefined => {
    const text = texts.get(path);
    const cache = text === undefined ? parsed : given;
    const known = cache.get(path);
    if (known) return known;
    const content = text ?? ts.sys.readFile(path);
    if (content === undefined) return undefined;
    // Stryker disable next-line BooleanLiteral: the binder sets the same parents when the checker is built, and a reference is read without them
    const file = ts.createSourceFile(path, content, version, true);
    cache.set(path, file);
    return file;
  };

  const host: ts.CompilerHost = {
    ...compilerHost,
    getSourceFile: (fileName, version) => {
      const path = normal(fileName);
      return isServed(path) ? sourceOf(path, version) : undefined;
    },
    fileExists: (fileName) => texts.has(normal(fileName)) || ts.sys.fileExists(fileName),
    // A given text may lie in a directory not on disk; the resolver then probes for the file.
    directoryExists: undefined,
    readFile: (fileName) => texts.get(normal(fileName)) ?? ts.sys.readFile(fileName),
    resolveModuleNameLiterals: (literals, containingFile) =>
      literals.map((literal) => ({ resolvedModule: resolveLiteral(literal, containingFile) })),
  };

  const resolveLiteral = (literal: ts.StringLiteralLike, containingFile: string) => {
    const module = ts.resolveModuleName(
      literal.text,
      containingFile,
      OPTIONS,
      host,
      resolutions
    ).resolvedModule;
    const path = module && normal(module.resolvedFileName);
    resolved.set(literal, path === undefined ? undefined : isServed(path) ? path : OUTSIDE);
    return module;
  };

  const roots = files.map(({ path }) => normal(path));
  const first = ts.createProgram({ rootNames: roots, options: OPTIONS, host });
  const referenced = roots.flatMap((root) => {
    const file = first.getSourceFile(root);
    if (!file) throw new Error(`The program holds no file at ${root}`);
    return references(file).map((literal) => resolveLiteral(literal, root)?.resolvedFileName);
  });
  const program = ts.createProgram({
    rootNames: [...roots, ...referenced.filter((name) => name !== undefined)],
    options: OPTIONS,
    host,
    oldProgram: first,
  });
  const checker = program.getTypeChecker();

  const moduleOf = (specifier: ts.StringLiteralLike): ts.SourceFile | null => {
    if (!resolved.has(specifier)) {
      throw new Error(`${nodeLine(specifier)}: "${specifier.text}" is no module the program read`);
    }
    const path = resolved.get(specifier);
    if (path === OUTSIDE) return null;
    if (path !== undefined) return program.getSourceFile(path) ?? null;
    if (isAppSpecifier(specifier.text)) {
      throw new Error(
        `${nodeLine(specifier)}: "${specifier.text}" names a module of the app that does not resolve`
      );
    }
    return null;
  };

  const dynamicImportOf = (start: ts.Node): ts.SourceFile | null => {
    let node = start;
    while (ts.isParenthesizedExpression(node) || ts.isAwaitExpression(node)) node = node.expression;
    if (!ts.isCallExpression(node) || node.expression.kind !== ts.SyntaxKind.ImportKeyword) {
      return null;
    }
    const [specifier] = node.arguments;
    return specifier && ts.isStringLiteralLike(specifier) ? moduleOf(specifier) : null;
  };

  const aliasSpecifier = (declaration: ts.Declaration) =>
    (
      ts.findAncestor(
        declaration,
        (node) => ts.isImportDeclaration(node) || ts.isExportDeclaration(node)
      ) as ts.ImportDeclaration | ts.ExportDeclaration | undefined
    )?.moduleSpecifier as ts.StringLiteralLike | undefined;

  const importedName = (declaration: ts.Declaration): string =>
    ts.isImportSpecifier(declaration) || ts.isExportSpecifier(declaration)
      ? (declaration.propertyName ?? declaration.name).text
      : ts.isImportClause(declaration)
        ? "default"
        : "*";

  /** The symbol a name stands for, or for a shorthand property, the value it takes. */
  const symbolOf = (name: ts.Identifier): ts.Symbol | undefined =>
    ts.isShorthandPropertyAssignment(name.parent) && name.parent.name === name
      ? checker.getShorthandAssignmentValueSymbol(name.parent)
      : checker.getSymbolAtLocation(name);

  /** The last alias of a chain whose target is outside the program, or null for a declared one. */
  const lastAlias = (start: ts.Symbol): ts.Declaration | null => {
    let symbol = start;
    while (symbol.flags & ts.SymbolFlags.Alias) {
      const next = checker.getImmediateAliasedSymbol(symbol);
      if (!next?.declarations?.length) return symbol.declarations![0];
      symbol = next;
    }
    return null;
  };

  const declarationsOfSymbol = (
    symbol: ts.Symbol | undefined,
    at: ts.Node
  ): readonly ts.Declaration[] | null => {
    if (!symbol) return null;
    const outside = lastAlias(symbol);
    if (outside) {
      const specifier = aliasSpecifier(outside);
      if (specifier && moduleOf(specifier) !== null) {
        throw new Error(
          `${nodeLine(at)}: "${importedName(outside)}" is not an export of "${specifier.text}"`
        );
      }
      return null;
    }
    const target = symbol.flags & ts.SymbolFlags.Alias ? checker.getAliasedSymbol(symbol) : symbol;
    return target.declarations?.length ? target.declarations : null;
  };

  return {
    checker,
    file: (path) => {
      const file = program.getSourceFile(normal(path));
      if (!file) throw new Error(`The program holds no file at ${path}`);
      return file;
    },
    moduleOf,
    dynamicImportOf,
    declarationsOf: (name) => declarationsOfSymbol(symbolOf(name), name),
    exportsOf: (module) =>
      new Map(
        checker
          .getExportsOfModule(checker.getSymbolAtLocation(module) as ts.Symbol)
          .flatMap((exported) => {
            const declarations = declarationsOfSymbol(exported, module);
            return declarations ? [[exported.name, declarations] as const] : [];
          })
      ),
    importOf: (name) => {
      const symbol = symbolOf(name);
      const outside = symbol && lastAlias(symbol);
      const specifier = outside && aliasSpecifier(outside);
      return outside && specifier ? { module: specifier.text, name: importedName(outside) } : null;
    },
  };
}
