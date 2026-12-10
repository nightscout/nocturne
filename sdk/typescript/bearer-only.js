#!/usr/bin/env node
/**
 * Leaves the TypeScript SDK one way to authenticate: the bearer scheme.
 * Usage: node bearer-only.js <openapi-v4.json>   (rewrites the file in place)
 *
 * Every operation accepts an OAuth access token or a pasted bearer token, and both arrive as
 * "Authorization: Bearer <token>". typescript-fetch writes the header once per scheme an operation
 * names, and its OAuth branch writes the bare token over the bearer branch's "Bearer <token>", so a
 * request carries a header Nocturne does not read. The other generators skip a scheme the caller
 * did not configure, and keep both.
 */
import { readFileSync, writeFileSync } from 'fs';

const [, , specPath] = process.argv;
if (!specPath) {
  console.error('Usage: node bearer-only.js <openapi-v4.json>');
  process.exit(1);
}

const spec = JSON.parse(readFileSync(specPath, 'utf8'));
const schemes = spec.components?.securitySchemes ?? {};
const isBearer = name => schemes[name]?.type === 'http' && schemes[name]?.scheme === 'bearer';
const isOAuth = name => schemes[name]?.type === 'oauth2';

let dropped = 0;
for (const operations of Object.values(spec.paths)) {
  for (const operation of Object.values(operations)) {
    if (!Array.isArray(operation?.security)) continue;
    if (!operation.security.some(requirement => Object.keys(requirement).some(isBearer))) continue;
    const kept = operation.security.filter(requirement => !Object.keys(requirement).some(isOAuth));
    dropped += operation.security.length - kept.length;
    operation.security = kept;
  }
}

const stillNamed = new Set(
  Object.values(spec.paths)
    .flatMap(operations => Object.values(operations))
    .flatMap(operation => operation?.security ?? [])
    .flatMap(requirement => Object.keys(requirement)));
for (const name of Object.keys(schemes)) {
  if (isOAuth(name) && !stillNamed.has(name)) delete schemes[name];
}

writeFileSync(specPath, JSON.stringify(spec, null, 2));
console.log(`Bearer only: dropped ${dropped} OAuth requirements`);
