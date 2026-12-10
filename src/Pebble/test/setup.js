// PebbleKit JS's `message_keys` module, which the SDK builds from package.json, for tests.
const Module = require('node:module');
const path = require('node:path');

const stub = path.join(__dirname, 'message-keys.js');
const resolve = Module._resolveFilename;
Module._resolveFilename = function (request, ...rest) {
  return resolve.call(this, request === 'message_keys' ? stub : request, ...rest);
};
