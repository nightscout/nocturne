// Reads enums out of the C# sources the JS tables mirror.
const fs = require('node:fs');
const path = require('node:path');

const repo = path.join(__dirname, '..', '..', '..');

function read(relative) {
  return fs.readFileSync(path.join(repo, relative), 'utf8');
}

function enumBody(source, name) {
  const match = new RegExp(String.raw`enum\s+${name}\s*\{([^}]*)\}`).exec(source);
  if (!match) {
    throw new Error(`enum ${name} not found`);
  }
  return match[1]
    .split('\n')
    .map((line) => line.replace(/\/\/.*$/, '').trim())
    .filter((line) => line && !line.startsWith('#['));
}

// Member names of a C# enum.
function csharpEnum(relative, name) {
  return enumBody(read(relative), name).map((line) => /^(\w+)/.exec(line)[1]);
}

module.exports = { csharpEnum };
