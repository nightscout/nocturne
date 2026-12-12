#!/usr/bin/env node --experimental-strip-types

import fs from "fs";
import path from "path";
import { fileURLToPath } from "url";

const here = path.dirname(fileURLToPath(import.meta.url));
const OPENAPI_PATH = path.join(here, "../../packages/api-client/src/openapi.json");
const OUTPUT_PATH = path.join(here, "../../packages/api-client/src/known-oauth-clients.ts");
const EXTENSION = "x-known-oauth-clients";

interface Client {
  softwareId: string;
  displayName: string;
  typicalScopes: string[];
}

const document = JSON.parse(fs.readFileSync(OPENAPI_PATH, "utf8")) as Record<string, unknown>;
const clients = document[EXTENSION];
if (!Array.isArray(clients) || clients.length === 0) {
  throw new Error(`${OPENAPI_PATH} has no ${EXTENSION} extension`);
}

const source = `// Generated from the ${EXTENSION} extension of openapi.json. Do not edit.

export interface KnownOAuthClient {
  readonly softwareId: string;
  readonly displayName: string;
  readonly typicalScopes: readonly string[];
}

export const KNOWN_OAUTH_CLIENTS: readonly KnownOAuthClient[] = ${JSON.stringify(
  (clients as Client[]).map(({ softwareId, displayName, typicalScopes }) => ({
    softwareId,
    displayName,
    typicalScopes,
  })),
  null,
  2,
)};
`;

fs.writeFileSync(OUTPUT_PATH, source);
console.log(`Wrote ${(clients as Client[]).length} known OAuth clients to ${OUTPUT_PATH}`);
