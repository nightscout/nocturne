// Writes the plugin as the one file that the Pebble app runs. The SDK bundles PebbleKit JS, but copies
// the plugin's script as it is, and a plugin has no `require`. build.sh runs this before the SDK.

var fs = require('fs');
var path = require('path');

var ROOT = path.join(__dirname, '..', '..');

function bundle() {
  var modules = {};

  function add(file) {
    var id = path.relative(ROOT, file).split(path.sep).join('/');
    if (modules[id]) {
      return id;
    }
    modules[id] = true;
    var source = fs.readFileSync(file, 'utf8');
    modules[id] = /\.json$/.test(file)
      ? 'module.exports = ' + source
      : source.replace(/require\('(\.[^']+)'\)/g, function (match, name) {
        return "require('" + add(require.resolve(path.join(path.dirname(file), name))) + "')";
      });
    return id;
  }

  var entry = add(path.join(__dirname, 'index.js'));
  var body = Object.keys(modules).map(function (id) {
    return JSON.stringify(id) + ': function (module, exports, require) {\n' + modules[id] + '\n}';
  }).join(',\n');
  return '(function (modules) {\n' +
    'var loaded = {};\n' +
    'function require(id) {\n' +
    '  if (!loaded[id]) {\n' +
    '    loaded[id] = { exports: {} };\n' +
    '    modules[id](loaded[id], loaded[id].exports, require);\n' +
    '  }\n' +
    '  return loaded[id].exports;\n' +
    '}\n' +
    'require(' + JSON.stringify(entry) + ');\n' +
    '})({\n' + body + '\n});\n';
}

if (require.main === module) {
  fs.writeFileSync(path.join(ROOT, 'plugin.js'), bundle());
}

module.exports = bundle;
