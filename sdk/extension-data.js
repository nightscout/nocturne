/** What the SDK scripts mean by a model with extension data, over the schemas of an OpenAPI description. */

/** The schema with every `$ref` and `allOf` part of it in one list. */
function partsOf(schemas, schema) {
  if (schema.$ref) return partsOf(schemas, schemas[schema.$ref.replace('#/components/schemas/', '')]);
  return [schema, ...(schema.allOf ?? []).flatMap(part => partsOf(schemas, part))];
}

export const propertiesOf = (schemas, schema) =>
  Object.assign({}, ...partsOf(schemas, schema).map(part => part.properties ?? {}));

/** Whether the schema has named properties and `additionalProperties` beside them. */
export const hasExtensionData = (schemas, schema) =>
  Object.keys(propertiesOf(schemas, schema)).length > 0
  && partsOf(schemas, schema).some(part => part.additionalProperties);
