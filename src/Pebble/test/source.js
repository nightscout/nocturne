// Reads enums out of the Rust and C# sources the JS tables mirror.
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

// [[name, value]] of a Rust enum, numbered implicitly from 0 where it gives no discriminant.
function rustEnum(relative, name) {
  let next = 0;
  return enumBody(read(relative), name).map((line) => {
    const [, member, value] = /^(\w+)(?:\s*=\s*(\d+))?,?$/.exec(line);
    const number = value === undefined ? next : Number(value);
    next = number + 1;
    return [member, number];
  });
}

// Member names of a C# enum.
function csharpEnum(relative, name) {
  return enumBody(read(relative), name).map((line) => /^(\w+)/.exec(line)[1]);
}

function rustConst(relative, name) {
  const match = new RegExp(String.raw`const\s+${name}\s*:\s*\w+\s*=\s*(\d+);`).exec(read(relative));
  if (!match) {
    throw new Error(`const ${name} not found`);
  }
  return Number(match[1]);
}

module.exports = { rustEnum, csharpEnum, rustConst };
