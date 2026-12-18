#!/usr/bin/env node
/**
 * Names the members of the spec's integer enums the way one SDK target names string enum members.
 *
 * sdk/filter-v4-spec.js gives each integer enum the API's own member names in `x-enum-varnames`.
 * openapi-generator writes those names verbatim, while it derives a string enum's member names
 * from its values in the target's own style. Each function below reproduces that derivation for a
 * PascalCase name (the filter admits no other), including how the target escapes a reserved word,
 * so an integer enum's members read like the string enum members beside them. C# and Kotlin keep
 * a PascalCase value as it is, so they need no step. The functions follow openapi-generator
 * v7.21.0; when the pinned version changes, compare them with the names the new version gives
 * string enum members.
 *
 * Usage: node name-integer-enum-members.js <openapi-v4.json> <swift|java|python|typescript|rust>
 * The spec is rewritten in place.
 */

const fs = require('fs');

// StringUtils.underscore: an acronym ends before a capital followed by two lowercase letters.
function underscore(name) {
  return name
    .replace(/([A-Z]+)([A-Z][a-z][a-z]+)/g, '$1_$2')
    .replace(/([a-z\d])([A-Z])/g, '$1_$2')
    .toLowerCase();
}

// StringUtils.camelize of an underscored name.
function pascalCase(underscored) {
  return underscored
    .split('_')
    .map((word) => word.charAt(0).toUpperCase() + word.slice(1))
    .join('');
}

// The reserved words Swift6ClientCodegen escapes in a case name, by prefixing an underscore.
const SWIFT_RESERVED = new Set(`
  as associatedtype associativity break case catch class continue convenience default defer deinit
  do dynamic else enum extension fallthrough false fileprivate final for func get guard if import
  in indirect infix init inout internal is lazy left let mutating nil none nonmutating open
  operator optional override postfix precedence prefix private protocol public repeat required
  rethrows return right self set static struct subscript super switch throw throws true try
  typealias unowned var weak where while
`.trim().split(/\s+/));

const nameMember = {
  // Swift6ClientCodegen.toEnumVarName: a name that starts as a capitalised word keeps its case
  // after the first letter, and any other name is lowercased whole. The reserved-word check
  // lowercases the whole name, so InOut becomes _inout as inout does.
  swift: (name) => {
    const camel = /^[A-Z][a-z0-9]+[a-zA-Z0-9]*$/.test(name)
      ? name.charAt(0).toLowerCase() + name.slice(1)
      : name.toLowerCase();
    return SWIFT_RESERVED.has(camel.toLowerCase()) ? `_${camel.toLowerCase()}` : camel;
  },
  // AbstractJavaCodegen renames a class member, which would clash with Object.getClass().
  java: (name) => (name.toLowerCase() === 'class' ? 'propertyClass' : underscore(name).toUpperCase()),
  python: (name) => name.toUpperCase(),
  typescript: (name) => pascalCase(underscore(name)),
  rust: (name) => {
    const pascal = pascalCase(underscore(name));
    return pascal === 'Self' ? 'VariantSelf' : pascal;
  },
};

// A name past the last value names the member that enumUnknownDefaultCase adds. Java would
// otherwise call it NUMBER_unknown_default_open_api in an integer enum, where a string enum has
// UNKNOWN_DEFAULT_OPEN_API. Swift already names it unknownDefaultOpenApi in both.
const unknownValueMember = { java: 'UNKNOWN_DEFAULT_OPEN_API' };

// Set on the spec, so a second run, which would restyle names already restyled, stops instead.
const NAMED_FOR = 'x-integer-enum-members-named-for';

function nameIntegerEnumMembers(node, target, path) {
  if (node === null || typeof node !== 'object') return;
  if (node.type === 'integer' && Array.isArray(node['x-enum-varnames'])) {
    const names = node['x-enum-varnames'].map(nameMember[target]);
    if (unknownValueMember[target]) names.push(unknownValueMember[target]);
    const repeated = names.filter((name, i) => names.indexOf(name) !== i);
    if (repeated.length > 0) {
      throw new Error(`${target} would name two members of ${path} ${repeated[0]}: rename one in the API.`);
    }
    node['x-enum-varnames'] = names;
  }
  for (const [key, value] of Object.entries(node)) {
    nameIntegerEnumMembers(value, target, `${path}/${key}`);
  }
}

const [specPath, target] = process.argv.slice(2);
if (!specPath || !Object.hasOwn(nameMember, target)) {
  console.error(`Usage: node name-integer-enum-members.js <spec> <${Object.keys(nameMember).join('|')}>`);
  process.exit(1);
}
const spec = JSON.parse(fs.readFileSync(specPath, 'utf8'));
if (spec[NAMED_FOR]) {
  console.error(`${specPath} already has integer enum members named for ${spec[NAMED_FOR]}.`);
  process.exit(1);
}
nameIntegerEnumMembers(spec, target, '#');
spec[NAMED_FOR] = target;
fs.writeFileSync(specPath, JSON.stringify(spec, null, 2));
