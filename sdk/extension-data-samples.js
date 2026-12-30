#!/usr/bin/env node
/**
 * Writes one filled object for each model that has named properties and extension data beside them
 * (`additionalProperties`), for sdk/tests/ExtensionDataTest.java to read and write with an SDK.
 * Usage: node extension-data-samples.js <openapi-v4.json> <samples.json>
 *
 * Read the filtered spec before sdk/kotlin/named-properties-only.js rewrites it: the models are found by the
 * extension data that step removes.
 */
import { mkdirSync, readFileSync, writeFileSync } from 'fs';
import { dirname } from 'path';

/** A field no model names. The test looks for it under the same name. */
const UNKNOWN_FIELD = 'notInTheDescription';

const [, , specPath, samplesPath] = process.argv;
if (!specPath || !samplesPath) {
  console.error('Usage: node extension-data-samples.js <openapi-v4.json> <samples.json>');
  process.exit(1);
}

const schemas = JSON.parse(readFileSync(specPath, 'utf8')).components.schemas;
const nameOf = ref => ref.replace('#/components/schemas/', '');

/** The schema with every `$ref` and `allOf` part of it in one list. */
function partsOf(schema) {
  if (schema.$ref) return partsOf(schemas[nameOf(schema.$ref)]);
  return [schema, ...(schema.allOf ?? []).flatMap(partsOf)];
}

const propertiesOf = schema => Object.assign({}, ...partsOf(schema).map(part => part.properties ?? {}));
const hasExtensionData = schema =>
  Object.keys(propertiesOf(schema)).length > 0 && partsOf(schema).some(part => part.additionalProperties);

const STRINGS = {
  'date-time': '2026-01-02T03:04:05Z',
  date: '2026-01-02',
  guid: '00000000-0000-4000-8000-000000000001',
  uuid: '00000000-0000-4000-8000-000000000001',
  byte: 'AQID',
};

/** A value of the schema, or undefined for a model that is already open in `within`. */
function sampleOf(schema, within = []) {
  if (schema.$ref) {
    const name = nameOf(schema.$ref);
    return within.includes(name) ? undefined : sampleOf(schemas[name], [...within, name]);
  }
  if (schema.oneOf) return sampleOf(schema.oneOf[0], within);
  if (schema.enum) return schema.enum[0];

  const properties = propertiesOf(schema);
  if (Object.keys(properties).length > 0) {
    const sample = {};
    for (const [name, property] of Object.entries(properties)) {
      const value = sampleOf(property, within);
      if (value !== undefined) sample[name] = value;
    }
    if (hasExtensionData(schema)) sample[UNKNOWN_FIELD] = { kept: [1, 'two'] };
    return sample;
  }
  switch (schema.type) {
    case 'string': return STRINGS[schema.format] ?? 'text';
    case 'integer': return 7;
    case 'number': return 2.5;
    case 'boolean': return true;
    case 'array': {
      const item = sampleOf(schema.items, within);
      return item === undefined ? undefined : [item];
    }
    case 'object': {
      const values = schema.additionalProperties;
      const value = values && typeof values === 'object' ? sampleOf(values, within) : 'text';
      return value === undefined ? undefined : { key: value };
    }
    default:
      return schema.allOf ? sampleOf(schema.allOf[0], within) : 'text';
  }
}

const samples = {};
for (const [name, schema] of Object.entries(schemas)) {
  if (hasExtensionData(schema)) samples[name] = sampleOf(schema, [name]);
}
if (Object.keys(samples).length === 0) {
  throw new Error(`${specPath} has no model with extension data: was it already rewritten?`);
}

mkdirSync(dirname(samplesPath), { recursive: true });
writeFileSync(samplesPath, JSON.stringify(samples, null, 2));
console.log(`Samples: ${Object.keys(samples).join(', ')}`);
