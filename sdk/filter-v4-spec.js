#!/usr/bin/env node
/**
 * Filters the full Nocturne OpenAPI spec down to the SDK surface:
 * the V4 endpoints plus the OAuth endpoints (/api/oauth/**) that native
 * clients need for Dynamic Client Registration and the device flow.
 * Usage: node filter-v4-spec.js <input-openapi.json> <output-openapi-v4.json>
 */
import { readFileSync, writeFileSync } from 'fs';

const [,, inputPath, outputPath] = process.argv;
if (!inputPath || !outputPath) {
  console.error('Usage: node filter-v4-spec.js <input> <output>');
  process.exit(1);
}

const spec = JSON.parse(readFileSync(inputPath, 'utf8'));

// Filter paths to /api/v4/** plus the OAuth endpoints (RFC 7591 dynamic
// client registration, RFC 8628 device flow, token/revoke) so generated
// SDKs can drive the full connect flow, not just the data API
const filteredPaths = {};
for (const [path, operations] of Object.entries(spec.paths)) {
  if (path.startsWith('/api/v4/') || path.startsWith('/api/oauth/')) {
    filteredPaths[path] = operations;
  }
}

// Collect all $ref references used by V4 paths
function collectRefs(obj, refs = new Set()) {
  if (obj === null || typeof obj !== 'object') return refs;
  if (obj['$ref'] && typeof obj['$ref'] === 'string') {
    const schemaName = obj['$ref'].replace('#/components/schemas/', '');
    if (obj['$ref'].startsWith('#/components/schemas/')) {
      refs.add(schemaName);
    }
  }
  for (const value of Object.values(obj)) {
    collectRefs(value, refs);
  }
  return refs;
}

// Iteratively resolve transitive schema references
const allSchemas = spec.components?.schemas || {};
const usedSchemaNames = collectRefs(filteredPaths);
let prevSize = 0;
while (usedSchemaNames.size > prevSize) {
  prevSize = usedSchemaNames.size;
  for (const name of [...usedSchemaNames]) {
    if (allSchemas[name]) {
      collectRefs(allSchemas[name], usedSchemaNames);
    }
  }
}

// Build filtered schemas
const filteredSchemas = {};
for (const name of usedSchemaNames) {
  if (allSchemas[name]) {
    filteredSchemas[name] = allSchemas[name];
  }
}

// Normalize property name the way OpenAPI Generator does:
// strip leading underscore, convert snake_case to camelCase
function normalize(name) {
  return name.replace(/^_/, '').replace(/_([a-z])/g, (_, c) => c.toUpperCase());
}

// Deduplicate allOf compositions: remove properties from composed object
// that resolve to the same generated field name as a parent property
// (e.g., parent has "id" and child has "_id" — both become "id" in codegen)
for (const schema of Object.values(filteredSchemas)) {
  if (!schema.allOf || schema.allOf.length < 2) continue;

  // Collect normalized property names from all $ref'd parent schemas
  const parentNormalized = new Set();
  for (const part of schema.allOf) {
    if (part['$ref']) {
      const parentName = part['$ref'].replace('#/components/schemas/', '');
      const parent = filteredSchemas[parentName];
      if (parent?.properties) {
        for (const prop of Object.keys(parent.properties)) {
          parentNormalized.add(normalize(prop));
        }
      }
    }
  }

  // Remove properties from inline composed objects that collide after normalization
  if (parentNormalized.size > 0) {
    for (const part of schema.allOf) {
      if (!part['$ref'] && part.properties) {
        for (const prop of Object.keys(part.properties)) {
          if (parentNormalized.has(normalize(prop))) {
            delete part.properties[prop];
          }
        }
      }
    }
  }
}

// Collapse NSwag's nullable-enum-ref query parameter idioms down to a plain
// $ref. NSwag emits an optional enum query param either doubly nested
// ({ oneOf: [{ nullable: true, oneOf: [{ $ref }] }] }) or, for a property of a
// [FromQuery] DTO, singly nested ({ nullable: true, oneOf: [{ $ref }] }).
// openapi-generator's swift6 target turns the first into a oneOf wrapper enum
// with no `asParameter` conformance, and its rust target types the second as
// `models::models::<Enum>`; neither compiles. The param is already optional
// (no `required: true`), so nullability adds nothing and the $ref can stand alone.
function unwrapNullableEnumParam(schema) {
  const isNullableRef = s =>
    s?.nullable === true && s.oneOf?.length === 1 && s.oneOf[0]['$ref'];
  if (isNullableRef(schema)) {
    return { '$ref': schema.oneOf[0]['$ref'] };
  }
  if (schema?.oneOf?.length === 1 && isNullableRef(schema.oneOf[0])) {
    return { '$ref': schema.oneOf[0].oneOf[0]['$ref'] };
  }
  return schema;
}

for (const operations of Object.values(filteredPaths)) {
  for (const operation of Object.values(operations)) {
    for (const param of operation.parameters ?? []) {
      if (param.schema) {
        param.schema = unwrapNullableEnumParam(param.schema);
      }
    }
  }
}

// NSwag closes every object schema with `additionalProperties: false`, which makes generated
// models reject any response field they do not know. SDKs outlive the server version they were
// built against, so the filtered spec leaves objects open.
function openObjectSchemas(node) {
  if (node === null || typeof node !== 'object') return;
  if (node.additionalProperties === false) delete node.additionalProperties;
  for (const value of Object.values(node)) {
    openObjectSchemas(value);
  }
}

openObjectSchemas(filteredSchemas);
openObjectSchemas(filteredPaths);

// NSwag lists an integer enum's member names in `x-enumNames`, but openapi-generator reads them
// from `x-enum-varnames` and otherwise names each member after its value (`_0` in Swift and
// Kotlin, `NUMBER_0` in Python), which says nothing of what the value means. A string enum's
// members are already named from their values, so string enums are left as they are.
//
// The generator writes `x-enum-varnames` verbatim. A PascalCase name is how the C# and Kotlin
// generators would name the member anyway, and sdk/name-integer-enum-members.js restyles it for
// the other targets as they would. Neither holds for other shapes (iOS, Type_1), so such a name
// stops the build rather than reach an SDK in a style unlike its other members.
const PASCAL_CASE = /^[A-Z][A-Za-z0-9]*$/;

function nameIntegerEnums(node, path) {
  if (node === null || typeof node !== 'object') return;
  const names = node['x-enumNames'];
  if (node.type === 'integer' && Array.isArray(node.enum) && Array.isArray(names)) {
    if (names.length !== node.enum.length) {
      throw new Error(`${path} has ${node.enum.length} values but ${names.length} x-enumNames.`);
    }
    const unusable = names.filter((name) => !PASCAL_CASE.test(name));
    if (unusable.length > 0) {
      throw new Error(`${path} has members ${unusable.join(', ')}, which are not PascalCase: rename them in the API.`);
    }
    node['x-enum-varnames'] = names;
  }
  for (const [key, value] of Object.entries(node)) {
    nameIntegerEnums(value, `${path}/${key}`);
  }
}

nameIntegerEnums(filteredSchemas, '#/components/schemas');
nameIntegerEnums(filteredPaths, '#/paths');

const output = {
  openapi: spec.openapi,
  info: {
    ...spec.info,
    title: 'Nocturne SDK',
    description: 'Nocturne V4 API SDK',
  },
  paths: filteredPaths,
  components: {
    ...spec.components,
    schemas: filteredSchemas,
  },
};

// Keep only the schemes SDK consumers can present — an OAuth access token or a
// pasted bearer token — and drop the requirements that name a removed scheme so
// no operation references a scheme the spec no longer defines.
const sdkSchemes = new Set();
if (output.components.securitySchemes) {
  const kept = {};
  for (const [name, scheme] of Object.entries(output.components.securitySchemes)) {
    if (scheme.type === 'oauth2' || (scheme.type === 'http' && scheme.scheme === 'bearer')) {
      kept[name] = scheme;
      sdkSchemes.add(name);
    }
  }
  output.components.securitySchemes = kept;
}

for (const operations of Object.values(filteredPaths)) {
  for (const operation of Object.values(operations)) {
    if (!Array.isArray(operation?.security)) continue;
    operation.security = operation.security.filter(
      requirement => Object.keys(requirement).every(name => sdkSchemes.has(name)));
    if (operation.security.length === 0) delete operation.security;
  }
}

writeFileSync(outputPath, JSON.stringify(output, null, 2));
console.log(`Filtered spec: ${Object.keys(filteredPaths).length} paths, ${Object.keys(filteredSchemas).length} schemas`);
