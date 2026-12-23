import { describe, it, expect } from "vitest";
import { readFileSync } from "node:fs";
import { relative } from "node:path";
import { fileURLToPath } from "node:url";
import ts from "typescript";
import { sourceFiles } from "../test-utils/source-files";
import {
  ANY_NAME,
  codeRoots,
  forEachCodeNode,
  namespaceRead,
  parseBarrel,
  parseTypeScript,
  readBarrel,
  remoteModuleOf,
  remoteUses,
  type RemoteBarrel,
} from "../test-utils/source-parse";
import { TREE_SCAN_TIMEOUT_MS } from "../test-utils/tree-scan";

/**
 * A command or form that invalidates a query makes the server read it again on every write. A query
 * no page, component or store calls has nobody to hand that answer to, so each write pays for a
 * request whose result is thrown away. A controller names what it invalidates in
 * `[RemoteCommand(Invalidates = ...)]`; this reads the refreshes the generator wrote from those
 * names and asks whether the app calls each query it refreshes.
 *
 * A generated query, command or form is also an endpoint of the web server, so one the app never
 * calls is surface that nobody uses. Its controller action drops `[RemoteQuery]`, `[RemoteCommand]`
 * or `[RemoteForm]`, which leaves the API endpoint and its client method in place, or `UNCALLED`
 * names it with the reason it stays.
 *
 * - A call is a named or renamed import of the query from its generated module or from the generated
 *   barrel (`#lib/api/generated/index.js`, resolved by the barrel's own exports), a namespace
 *   import of that module that reads the name off it, or an `export ... from` of it. A type-only
 *   import is not a call. The generated modules and the tests are not callers.
 * - A refresh is `requested(query, Infinity)` or `query(...).refresh()` in a generated module, where
 *   the query is its own or one the module imports from another generated module.
 * - A dynamic import of a module that is destructured on the spot calls the names it takes. Any other
 *   dynamic import, or `export *`, counts as a call of every query in the module, so the guard
 *   stays quiet about a module it cannot read names from. The same two shapes on the barrel count
 *   for every module the barrel names; a namespace import or a named re-export of the barrel
 *   resolves each name through it.
 */
const SRC = fileURLToPath(new URL("../..", import.meta.url));
const GENERATED_DIR = "lib/api/generated/";
let cachedBarrel: RemoteBarrel | undefined;
const readGeneratedBarrel = () => (cachedBarrel ??= readBarrel(`${SRC}${GENERATED_DIR}`));

interface Source {
  file: string;
  source: string;
}

/** A remote function, by the generated module that defines it. */
interface RemoteFunction {
  module: string;
  name: string;
}

/** The functions the app does not call and that stay generated, by the reason they stay. */
const UNCALLED: { reason: string; functions: string[] }[] = [
  {
    reason: "the controller governs access, so its attribute edit waits for an access review",
    functions: [
      "alertInvites.generated.remote#createInvite",
      "alertInvites.generated.remote#redeemInvite",
      "alertInvites.generated.remote#revokeInvite",
      "alertInvites.generated.remote#validateInvite",
      "clientDevices.generated.remote#getActiveIntents",
      "clockFaceAlerts.generated.remote#acknowledgeClockAlert",
      "clockFaceAlerts.generated.remote#getClockAlerts",
      "clockFaceAlerts.generated.remote#markClockAlertSeen",
      "clockFaceAlerts.generated.remote#snoozeClockAlert",
      "clockFaceDatas.generated.remote#getClockFaceChart",
      "clockFaces.generated.remote#getGlucose",
      "connectedApps.generated.remote#list",
      "directGrants.generated.remote#list",
      "memberInvites.generated.remote#getEffectivePermissions",
      "membershipRequests.generated.remote#createRequest",
      "membershipRequests.generated.remote#getMyRequest",
      "oidcProviderAdmins.generated.remote#getById",
      "oidcProviderAdmins.generated.remote#testExisting",
      "peerAdmins.generated.remote#blockKey",
      "peerAdmins.generated.remote#getAddressRules",
      "peerAdmins.generated.remote#getKeyBlocks",
      "peerAdmins.generated.remote#getPeers",
      "peerAdmins.generated.remote#refresh",
      "peerAdmins.generated.remote#reinstate",
      "peerAdmins.generated.remote#removeAddressRule",
      "peerAdmins.generated.remote#reviewIdentity",
      "peerAdmins.generated.remote#setAddressRule",
      "peerAdmins.generated.remote#suspend",
      "peerAdmins.generated.remote#unblockKey",
      "platformSettings.generated.remote#get",
      "platforms.generated.remote#createTenant",
      "platforms.generated.remote#getTenants",
      "relayDiscords.generated.remote#getRelayDiscordStatus",
      "services.generated.remote#getApiInfo",
      "services.generated.remote#getAvailableConnectors",
      "services.generated.remote#getConnectorSyncStatus",
      "services.generated.remote#getDataSource",
      "tenantAppearances.generated.remote#getTenantAppearance",
      "tenantDirectGrants.generated.remote#create",
      "tenantDirectGrants.generated.remote#list",
      "tenantDirectGrants.generated.remote#revoke",
      "tenants.generated.remote#addMember",
      "tenants.generated.remote#attachOidcIdentity",
      "tenants.generated.remote#create",
      "tenants.generated.remote#getMemberCredentials",
      "tenants.generated.remote#provision",
      "tenants.generated.remote#remove",
      "tenants.generated.remote#removeMember",
      "tenants.generated.remote#removeOidcIdentity",
      "tenants.generated.remote#removePasskeyCredential",
    ],
  },
  {
    reason:
      "the action handles the credentials of a data source, so its attribute edit waits for the same review",
    functions: [
      "configurations.generated.remote#verifyCredentials",
      "googleHealths.generated.remote#completeGoogleHealth",
    ],
  },
  {
    reason:
      "the attribute is on `V4ReadOnlyControllerBase.GetAll`, which also serves controllers the app calls",
    functions: [
      "basalInjections.generated.remote#getAll",
      "bgChecks.generated.remote#getAll",
      "bolus.generated.remote#getAll",
      "calibrations.generated.remote#getAll",
      "carbIntakes.generated.remote#getAll",
      "meterGlucoses.generated.remote#getAll",
      "notes.generated.remote#getAll",
      "pumpSnapshots.generated.remote#getAll",
      "tempBasals.generated.remote#getAll",
      "uploaderSnapshots.generated.remote#getAll",
    ],
  },
  {
    reason:
      "the attribute is on `V4CrudControllerBase`, which also serves controllers the app calls",
    functions: [
      "bolusCalculations.generated.remote#create",
      "bolusCalculations.generated.remote#remove",
      "bolusCalculations.generated.remote#update",
      "calibrations.generated.remote#create",
      "calibrations.generated.remote#remove",
      "calibrations.generated.remote#update",
      "meterGlucoses.generated.remote#create",
      "meterGlucoses.generated.remote#remove",
      "meterGlucoses.generated.remote#update",
      "sensorGlucoses.generated.remote#create",
      "sensorGlucoses.generated.remote#remove",
      "sensorGlucoses.generated.remote#update",
      "tempBasals.generated.remote#create",
      "tempBasals.generated.remote#remove",
      "tempBasals.generated.remote#update",
    ],
  },
];

const key = (fn: RemoteFunction) => `${fn.module}#${fn.name}`;

function readSources(): { generated: Source[]; app: Source[] } {
  const files = sourceFiles(SRC, { extensions: [".svelte", ".ts"] })
    .filter((path) => !path.endsWith(".test.ts"))
    .map((path) => ({
      file: relative(SRC, path).replaceAll("\\", "/"),
      source: readFileSync(path, "utf8"),
    }));
  return {
    generated: files.filter(
      ({ file }) => file.startsWith(GENERATED_DIR) && file.endsWith(".generated.remote.ts")
    ),
    app: files.filter(({ file }) => !file.startsWith(GENERATED_DIR)),
  };
}

let cached: ReturnType<typeof readSources> | undefined;
const sources = () => (cached ??= readSources());

/** Each query a generated module refreshes after a write, with the commands that refresh it. */
function refreshedQueries(
  generated: Source[]
): Map<string, { query: RemoteFunction; by: string[] }> {
  const refreshed = new Map<string, { query: RemoteFunction; by: string[] }>();

  for (const { file, source } of generated) {
    const module = remoteModuleOf(file);
    const sourceFile = parseTypeScript(file, source);
    const imported = new Map<string, RemoteFunction>();

    for (const statement of sourceFile.statements) {
      if (!ts.isImportDeclaration(statement) || !ts.isStringLiteral(statement.moduleSpecifier)) {
        continue;
      }
      const specifier = statement.moduleSpecifier.text;
      const bindings = statement.importClause?.namedBindings;
      if (
        !specifier.endsWith(".generated.remote.js") ||
        !bindings ||
        !ts.isNamedImports(bindings)
      ) {
        continue;
      }
      for (const element of bindings.elements) {
        imported.set(element.name.text, {
          module: remoteModuleOf(specifier),
          name: (element.propertyName ?? element.name).text,
        });
      }
    }

    const resolve = (local: string): RemoteFunction =>
      imported.get(local) ?? { module, name: local };

    const visit = (node: ts.Node, command: string | undefined): void => {
      let current = command;
      if (
        ts.isVariableDeclaration(node) &&
        ts.isIdentifier(node.name) &&
        node.initializer &&
        ts.isCallExpression(node.initializer)
      ) {
        current = node.name.text;
      }

      let local: string | undefined;
      if (
        ts.isCallExpression(node) &&
        ts.isIdentifier(node.expression) &&
        node.expression.text === "requested" &&
        node.arguments[0] &&
        ts.isIdentifier(node.arguments[0])
      ) {
        local = node.arguments[0].text;
      } else if (
        ts.isCallExpression(node) &&
        ts.isPropertyAccessExpression(node.expression) &&
        node.expression.name.text === "refresh" &&
        ts.isCallExpression(node.expression.expression) &&
        ts.isIdentifier(node.expression.expression.expression)
      ) {
        local = node.expression.expression.expression.text;
      }

      if (local && current) {
        const query = resolve(local);
        const entry = refreshed.get(key(query)) ?? { query, by: [] };
        if (!entry.by.includes(`${module}.${current}`)) entry.by.push(`${module}.${current}`);
        refreshed.set(key(query), entry);
      }

      ts.forEachChild(node, (child) => visit(child, current));
    };
    visit(sourceFile, undefined);
  }

  return refreshed;
}

/** The functions the app calls, as `module#name`. */
function calledFunctions(app: Source[], barrel: RemoteBarrel = readGeneratedBarrel()): Set<string> {
  const called = new Set<string>();

  for (const { file, source } of app) {
    if (!source.includes("generated")) continue;
    const roots = codeRoots(file, source);
    const { uses, namespaces } = remoteUses(roots, barrel);
    for (const { module, name } of uses) called.add(key({ module, name }));
    if (namespaces.length === 0) continue;

    forEachCodeNode(roots, (node) => {
      if (!ts.isPropertyAccessExpression(node) || !ts.isIdentifier(node.expression)) return;
      for (const namespace of namespaces) {
        if (namespace.local !== node.expression.text) continue;
        const read = namespaceRead(namespace, node.name.text, barrel);
        if (read) called.add(key(read));
      }
    });
  }

  return called;
}

const isCalled = (called: Set<string>, fn: RemoteFunction) =>
  called.has(key(fn)) || called.has(key({ ...fn, name: ANY_NAME }));

const BUILDERS = ["query", "command", "form"];

/** Every `query(...)`, `query.batch(...)`, `command(...)` or `form(...)` a generated module exports. */
function generatedFunctions(generated: Source[]): RemoteFunction[] {
  return generated.flatMap(({ file, source }) =>
    parseTypeScript(file, source).statements.flatMap((statement) => {
      if (!ts.isVariableStatement(statement)) return [];
      return statement.declarationList.declarations.flatMap(({ name, initializer }) => {
        if (!ts.isIdentifier(name) || !initializer || !ts.isCallExpression(initializer)) return [];
        const callee = initializer.expression;
        const builder = ts.isPropertyAccessExpression(callee) ? callee.expression : callee;
        return ts.isIdentifier(builder) && BUILDERS.includes(builder.text)
          ? [{ module: remoteModuleOf(file), name: name.text }]
          : [];
      });
    })
  );
}

/**
 * The uncalled functions that `allowed` does not name, and the names in `allowed` that are stale:
 * the app calls the function, or no module generates it.
 */
function uncalledFunctions(
  input: { generated: Source[]; app: Source[] },
  allowed: string[],
  barrel?: RemoteBarrel
): { unlisted: string[]; stale: string[] } {
  const called = calledFunctions(input.app, barrel);
  const uncalled = generatedFunctions(input.generated)
    .filter((fn) => !isCalled(called, fn))
    .map(key);
  return {
    unlisted: uncalled.filter((name) => !allowed.includes(name)),
    stale: allowed.filter((name) => !uncalled.includes(name)),
  };
}

/** The refreshed queries the app never calls. */
function unreadRefreshes(input: { generated: Source[]; app: Source[] }, barrel?: RemoteBarrel) {
  const called = calledFunctions(input.app, barrel);
  return [...refreshedQueries(input.generated).values()]
    .filter(({ query }) => !isCalled(called, query))
    .map(({ query, by }) => ({ query: key(query), by }));
}

const generatedModule = `
import { query, command, requested } from '#lib/api/remote-server.js';
import { refreshInvalidated } from './invalidation.generated.js';
import { getConnections } from './services.generated.remote.js';
export const list = query(async () => []);
export const create = command(async () => {
  await refreshInvalidated('create', [
    () => list(undefined).refresh(),
    () => requested(list, Infinity).refreshAll(),
    () => requested(getConnections, Infinity).refreshAll()
  ]);
});
`;
const generated = [{ file: `${GENERATED_DIR}grants.generated.remote.ts`, source: generatedModule }];
const caller = (source: string) => [{ file: "routes/a.ts", source }];

describe("queries a command or form refreshes", () => {
  it(
    "are all called by the app",
    () => {
      const input = sources();

      // An empty result is the pass condition, so a walk that found no refreshes would pass for the
      // wrong reason.
      expect(refreshedQueries(input.generated).size).toBeGreaterThan(100);
      expect(unreadRefreshes(input)).toEqual([]);
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("finds a refreshed query nothing calls, and the command that refreshes it", () => {
    expect(unreadRefreshes({ generated, app: [] })).toEqual([
      { query: "grants.generated.remote#list", by: ["grants.generated.remote.create"] },
      {
        query: "services.generated.remote#getConnections",
        by: ["grants.generated.remote.create"],
      },
    ]);
  });

  it("reads a named, a renamed and a namespace import as a call", () => {
    const named = `import { list } from "$lib/api/generated/grants.generated.remote";`;
    const renamed = `import { list as grants } from "#lib/api/generated/grants.generated.remote.js";`;
    const namespace = `import * as grants from "$lib/api/generated/grants.generated.remote";\ngrants.list();`;
    const connections = `import { getConnections } from "$lib/api/generated/services.generated.remote";`;

    for (const source of [named, renamed, namespace]) {
      const unread = unreadRefreshes({ generated, app: caller(`${source}\n${connections}`) });
      expect(unread, source).toEqual([]);
    }
  });

  it("does not read a name in another module, or an unused namespace, as a call", () => {
    const elsewhere = `import { list } from "$lib/api/generated/other.generated.remote";`;
    const namespace = `import * as grants from "$lib/api/generated/grants.generated.remote";\ngrants.create();`;

    for (const source of [elsewhere, namespace]) {
      const unread = unreadRefreshes({ generated, app: caller(source) });
      expect(
        unread.map(({ query }) => query),
        source
      ).toContain("grants.generated.remote#list");
    }
  });

  it("reads a dynamic import of a module as a call of its queries", () => {
    const source = `const m = await import("$lib/api/generated/grants.generated.remote.js");`;

    expect(unreadRefreshes({ generated, app: caller(source) }).map(({ query }) => query)).toEqual([
      "services.generated.remote#getConnections",
    ]);
  });

  it("reads an import in a Svelte script as a call", () => {
    const source = `<script lang="ts">\n  import { list, } from "$lib/api/generated/grants.generated.remote";\n</script>`;

    expect(
      unreadRefreshes({ generated, app: [{ file: "routes/a.svelte", source }] }).map(
        ({ query }) => query
      )
    ).not.toContain("grants.generated.remote#list");
  });

  const barrel = parseBarrel(
    `export * from './all.generated.remote';\nexport { list as renamedList } from './grants.generated.remote';\nexport { getConnections } from './services.generated.remote';`,
    () =>
      `const hidden = 1;\nexport const everything = query(async () => []);\nexport function other() {}`
  );

  it("resolves an import through the barrel to the module it comes from", () => {
    const source = `import { renamedList, getConnections } from "#lib/api/generated/index.js";`;

    expect(unreadRefreshes({ generated, app: caller(source) }, barrel)).toEqual([]);
    for (const specifier of ["$lib/api/generated", "$lib/api/generated/index"]) {
      const bare = `import { renamedList, getConnections } from "${specifier}";`;
      expect(unreadRefreshes({ generated, app: caller(bare) }, barrel), specifier).toEqual([]);
    }
  });

  it("reads the names `export *` gives the barrel from the module", () => {
    expect([...barrel.keys()].sort()).toEqual([
      "everything",
      "getConnections",
      "other",
      "renamedList",
    ]);
  });

  it("reads a re-export of a generated module as a use", () => {
    const named = `export { list as grantList } from "#lib/api/generated/grants.generated.remote.js";`;
    const all = `export * from "#lib/api/generated/services.generated.remote.js";`;

    expect(unreadRefreshes({ generated, app: caller(`${named}\n${all}`) }, barrel)).toEqual([]);
    expect(
      unreadRefreshes({ generated, app: caller(named) }, barrel).map(({ query }) => query)
    ).toEqual(["services.generated.remote#getConnections"]);
  });

  const unreadQueries = (source: string) =>
    unreadRefreshes({ generated, app: caller(source) }, barrel).map(({ query }) => query);

  it("reads a named re-export through the barrel as a use of the name it resolves to", () => {
    const both = `export { renamedList, getConnections } from "$lib/api/generated";`;
    const one = `export { renamedList } from "#lib/api/generated/index.js";`;

    expect(unreadQueries(both)).toEqual([]);
    expect(unreadQueries(one)).toEqual(["services.generated.remote#getConnections"]);
  });

  it("reads `export *` and a dynamic import of the barrel as a use of every module it names", () => {
    expect(unreadQueries(`export * from "$lib/api/generated";`)).toEqual([]);
    expect(unreadQueries(`const m = await import("#lib/api/generated/index.js");`)).toEqual([]);
  });

  it("reads each property taken off a namespace import of the barrel through the barrel", () => {
    const head = `import * as api from "$lib/api/generated";`;

    expect(unreadQueries(`${head}\napi.renamedList();\napi.getConnections();`)).toEqual([]);
    expect(unreadQueries(`${head}\napi.renamedList();`)).toEqual([
      "services.generated.remote#getConnections",
    ]);
    expect(unreadQueries(`${head}\napi.notInTheBarrel();`)).toContain(
      "grants.generated.remote#list"
    );
  });

  it("does not read a type-only import or re-export as a use", () => {
    const sources = [
      `import type { list } from "$lib/api/generated/grants.generated.remote";`,
      `import { type list } from "$lib/api/generated/grants.generated.remote";`,
      `export type { list } from "$lib/api/generated/grants.generated.remote";`,
      `export { type list } from "$lib/api/generated/grants.generated.remote";`,
      `import type { renamedList } from "$lib/api/generated";`,
    ];

    for (const source of sources) {
      const unread = unreadRefreshes({ generated, app: caller(source) }, barrel);
      expect(
        unread.map(({ query }) => query),
        source
      ).toContain("grants.generated.remote#list");
    }
  });
});

describe("functions the generator writes", () => {
  const LIST = "grants.generated.remote#list";
  const calling = (source: string) => ({ generated, app: caller(source) });
  const CREATE = "grants.generated.remote#create";
  const callsList = `import { list } from "#lib/api/generated/grants.generated.remote.js";`;

  it(
    "are called by the app or named with a reason",
    () => {
      const input = sources();

      expect(generatedFunctions(input.generated).length).toBeGreaterThan(500);
      expect(
        uncalledFunctions(
          input,
          UNCALLED.flatMap(({ functions }) => functions)
        )
      ).toEqual({ unlisted: [], stale: [] });
    },
    TREE_SCAN_TIMEOUT_MS
  );

  it("are the queries, batched ones too, the commands and the forms", () => {
    const batched = {
      file: `${GENERATED_DIR}notes.generated.remote.ts`,
      source: `export const byId = query.batch(z.string(), async () => () => 1);\nexport const save = form(z.string(), async () => 1);\nexport const total = count();`,
    };

    expect(generatedFunctions([...generated, batched]).map(key)).toEqual([
      LIST,
      CREATE,
      "notes.generated.remote#byId",
      "notes.generated.remote#save",
    ]);
  });

  it("fail when nothing calls them and no entry names them", () => {
    expect(uncalledFunctions({ generated, app: [] }, [])).toEqual({
      unlisted: [LIST, CREATE],
      stale: [],
    });
  });

  it("pass when the app calls them, by name or through a dynamic import", () => {
    const dynamic = `const m = await import("#lib/api/generated/grants.generated.remote.js");`;

    const both = `${callsList}\nimport { create } from "$lib/api/generated/grants.generated.remote";`;

    for (const source of [both, dynamic]) {
      expect(uncalledFunctions(calling(source), []), source).toEqual({ unlisted: [], stale: [] });
    }
    expect(uncalledFunctions(calling(callsList), []).unlisted).toEqual([CREATE]);
  });

  it("pass when a destructured dynamic import takes them, and fail when it takes another name", () => {
    const from = (specifier: string, pattern: string) =>
      `const ${pattern} = await import("${specifier}");`;
    const module = "#lib/api/generated/grants.generated.remote.js";
    const index = "#lib/api/generated/index.js";
    const barrel: RemoteBarrel = new Map([
      ["list", { module: "grants.generated.remote", name: "list" }],
      ["revoke", { module: "grants.generated.remote", name: "revoke" }],
    ]);

    for (const specifier of [module, index]) {
      for (const pattern of ["{ list }", "{ revoke, list: grants }", "{ revoke, ...rest }"]) {
        const source = from(specifier, pattern);
        expect(uncalledFunctions(calling(source), [CREATE], barrel).unlisted, source).toEqual([]);
      }
      const other = from(specifier, "{ revoke }");
      expect(uncalledFunctions(calling(other), [CREATE], barrel).unlisted, other).toEqual([LIST]);
    }
  });

  it("pass uncalled when an entry names them", () => {
    expect(uncalledFunctions({ generated, app: [] }, [LIST, CREATE])).toEqual({
      unlisted: [],
      stale: [],
    });
  });

  it("fail on an entry whose function gained a caller or is no longer generated", () => {
    const gone = "grants.generated.remote#gone";

    expect(uncalledFunctions(calling(callsList), [LIST, CREATE, gone])).toEqual({
      unlisted: [],
      stale: [LIST, gone],
    });
  });
});
