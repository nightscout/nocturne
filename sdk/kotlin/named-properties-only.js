#!/usr/bin/env node
/**
 * Leaves the Kotlin SDK's models their named properties only.
 * Usage: node named-properties-only.js <openapi-v4.json>   (rewrites the file in place)
 *
 * The kotlin generator makes a model that has `additionalProperties` a subclass of HashMap, and Gson reads and
 * writes any Map by its entries alone: such a model is read with every named property empty and sent as `{}`.
 * Without `additionalProperties` it is a plain data class. Gson then skips a field the class does not name, so a
 * client that reads an object and sends it back leaves that field out. The other generators keep the two apart, so
 * they keep the description as it is. A schema with no named properties is a map and stays one.
 */
import { readFileSync, writeFileSync } from 'fs';
import { hasExtensionData } from '../extension-data.js';

const [, , specPath] = process.argv;
if (!specPath) {
  console.error('Usage: node named-properties-only.js <openapi-v4.json>');
  process.exit(1);
}

const spec = JSON.parse(readFileSync(specPath, 'utf8'));

const { schemas, ...otherComponents } = spec.components;

let closed = 0;
function closeNamed(schema) {
  if (schema === null || typeof schema !== 'object' || schema.$ref) return;
  if (hasExtensionData(schemas, schema)) {
    for (const part of [schema, ...(schema.allOf ?? [])]) delete part.additionalProperties;
    closed++;
  }
  Object.values(schema.properties ?? {}).forEach(closeNamed);
  [schema.allOf, schema.oneOf, schema.anyOf].flatMap(parts => parts ?? []).forEach(closeNamed);
  closeNamed(schema.items ?? null);
  closeNamed(schema.additionalProperties ?? null);
}

/** Closes each schema outside `components.schemas`: of a parameter, a request body or a response. */
function closeInline(node) {
  if (node === null || typeof node !== 'object') return;
  for (const [key, value] of Object.entries(node)) (key === 'schema' ? closeNamed : closeInline)(value);
}

Object.values(schemas).forEach(closeNamed);
closeInline(spec.paths);
closeInline(otherComponents);

writeFileSync(specPath, JSON.stringify(spec, null, 2));
console.log(`Named properties only: ${closed} schemas`);
