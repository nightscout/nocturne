#!/usr/bin/env node
/**
 * Leaves the Kotlin SDK's models their named properties only.
 * Usage: node named-properties-only.js <openapi-v4.json>   (rewrites the file in place)
 *
 * The kotlin generator makes a model that has `additionalProperties` a subclass of HashMap, and Gson reads and
 * writes any Map by its entries alone: such a model is read with every named property empty and sent as `{}`.
 * Without `additionalProperties` it is a plain data class, and Gson skips a field it does not name. The other
 * generators keep the two apart, so they keep the description as it is. A schema with no named properties is a map
 * and stays one.
 */
import { readFileSync, writeFileSync } from 'fs';

const [, , specPath] = process.argv;
if (!specPath) {
  console.error('Usage: node named-properties-only.js <openapi-v4.json>');
  process.exit(1);
}

const spec = JSON.parse(readFileSync(specPath, 'utf8'));

let closed = 0;
function closeNamed(schema) {
  if (schema === null || typeof schema !== 'object') return;
  if (schema.additionalProperties && Object.keys(schema.properties ?? {}).length > 0) {
    delete schema.additionalProperties;
    closed++;
  }
  Object.values(schema).forEach(closeNamed);
}

closeNamed(spec.components.schemas);
closeNamed(spec.paths);

writeFileSync(specPath, JSON.stringify(spec, null, 2));
console.log(`Named properties only: ${closed} schemas`);
