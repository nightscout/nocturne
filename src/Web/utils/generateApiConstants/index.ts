#!/usr/bin/env node --experimental-strip-types

/** Writes the lists the API publishes as `x-` extensions of openapi.json as TypeScript constants. */
import fs from "fs";
import path from "path";
import { fileURLToPath } from "url";

const here = path.dirname(fileURLToPath(import.meta.url));
const OPENAPI_PATH = path.join(here, "../../packages/api-client/src/openapi.json");
const KNOWN_OAUTH_CLIENTS_PATH = path.join(
  here,
  "../../packages/api-client/src/known-oauth-clients.ts"
);
const CREDENTIAL_ROUTES_PATH = path.join(
  here,
  "../../packages/api-client/src/credential-routes.ts"
);
const SCOPE_RULES_PATH = path.join(here, "../../packages/api-client/src/scope-rules.ts");
const DATA_SOURCES_PATH = path.join(here, "../../packages/api-client/src/data-sources.ts");

interface Client {
  softwareId: string;
  displayName: string;
  typicalScopes: string[];
}

interface Credentials {
  routes: { path: string; except: string[] }[];
  queryParameters: string[];
  returnAddressParameters: string[];
}

interface ScopeRules {
  coverage: { scope: string; covers: string[] }[];
  chartScopes: string[];
}

interface DataSources {
  connectors: { id: string; name: string; dataTypes: string[]; activeThresholdMinutes: number }[];
  uploaders: { id: string; name: string; platform: string; category: string }[];
}

const document = JSON.parse(fs.readFileSync(OPENAPI_PATH, "utf8")) as Record<string, unknown>;

function filled<T>(list: readonly T[] | undefined, name: string): readonly T[] {
  if (!Array.isArray(list) || list.length === 0) {
    throw new Error(`${OPENAPI_PATH} has no ${name} extension`);
  }
  return list;
}

function write(output: string, extension: string, body: string): void {
  fs.writeFileSync(
    output,
    `// Generated from the ${extension} extension of openapi.json. Do not edit.\n\n${body}`
  );
  console.log(`Wrote ${output}`);
}

const constant = (value: unknown) => JSON.stringify(value, null, 2);

const clients = filled(
  document["x-known-oauth-clients"] as Client[] | undefined,
  "x-known-oauth-clients"
).map(({ softwareId, displayName, typicalScopes }) => ({ softwareId, displayName, typicalScopes }));

write(
  KNOWN_OAUTH_CLIENTS_PATH,
  "x-known-oauth-clients",
  `export interface KnownOAuthClient {
  readonly softwareId: string;
  readonly displayName: string;
  readonly typicalScopes: readonly string[];
}

export const KNOWN_OAUTH_CLIENTS: readonly KnownOAuthClient[] = ${constant(clients)};
`
);

const credentials = document["x-credential-routes"] as Credentials | undefined;
const routes = filled(credentials?.routes, "x-credential-routes").map(({ path, except }) => ({
  path,
  except,
}));

write(
  CREDENTIAL_ROUTES_PATH,
  "x-credential-routes",
  `export interface CredentialRoute {
  /** The segments up to the credential: \`{name}\` is a credential, \`*\` any other parameter. */
  readonly path: string;
  /** The values of the last segment that name another route, compared without case. */
  readonly except: readonly string[];
}

/** Every route whose path holds a credential, the longest first. */
export const CREDENTIAL_ROUTES: readonly CredentialRoute[] = ${constant(routes)};

/** The query parameters whose value is a credential. */
export const CREDENTIAL_QUERY_PARAMETERS: readonly string[] = ${constant(
    filled(credentials?.queryParameters, "x-credential-routes")
  )};

/** The query parameters that hold the address of a page to return to. */
export const RETURN_ADDRESS_PARAMETERS: readonly string[] = ${constant(
    filled(credentials?.returnAddressParameters, "x-credential-routes")
  )};
`
);

const rules = document["x-scope-rules"] as ScopeRules | undefined;

write(
  SCOPE_RULES_PATH,
  "x-scope-rules",
  `/** Each scope that gives other scopes, with those scopes. */
export const SCOPE_COVERAGE: readonly {
  readonly scope: string;
  readonly covers: readonly string[];
}[] = ${constant(
    filled(rules?.coverage, "x-scope-rules").map(({ scope, covers }) => ({ scope, covers }))
  )};

/** Any one of these scopes opens the dashboard chart. */
export const CHART_SCOPES: readonly string[] = ${constant(filled(rules?.chartScopes, "x-scope-rules"))};
`
);

const sources = document["x-data-sources"] as DataSources | undefined;

write(
  DATA_SOURCES_PATH,
  "x-data-sources",
  `export interface ConnectorSource {
  readonly id: string;
  readonly name: string;
  readonly dataTypes: readonly string[];
  /** How long the connector can be quiet and still count as active. A batch connector has 180. */
  readonly activeThresholdMinutes: number;
}

export interface UploaderSource {
  readonly id: string;
  readonly name: string;
  readonly platform: "Android" | "iOS" | "Desktop" | "Web" | "Mobile";
  readonly category: "Cgm" | "AidSystem" | "Uploader";
}

export const CONNECTOR_SOURCES = ${constant(
    filled(sources?.connectors, "x-data-sources")
  )} as const satisfies readonly ConnectorSource[];

export const UPLOADER_SOURCES = ${constant(
    filled(sources?.uploaders, "x-data-sources")
  )} as const satisfies readonly UploaderSource[];

export type ConnectorId = (typeof CONNECTOR_SOURCES)[number]["id"];
export type UploaderId = (typeof UPLOADER_SOURCES)[number]["id"];
`
);
