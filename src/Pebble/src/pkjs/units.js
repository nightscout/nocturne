// The unit to show glucose in: the person's setting, or the server's own, read at most hourly.

var settings = require('./settings');

var UnitsSetting = settings.UnitsSetting;

var KEY = 'nocturne.units';
var MAX_AGE_MS = 60 * 60 * 1000;

// `deps`: { client, store, now }.
function read(deps, server) {
  var setting = settings.read(deps.store).units;
  if (setting !== UnitsSetting.Server) {
    return Promise.resolve(setting);
  }
  var cached = deps.store.get(KEY);
  if (cached && cached.server !== server) {
    cached = null;
  }
  if (cached && deps.now() - cached.at < MAX_AGE_MS) {
    return Promise.resolve(cached.unit);
  }
  return deps.client.units(server).then(function (unit) {
    deps.store.set(KEY, { server: server, unit: unit, at: deps.now() });
    return unit;
  }, function (error) {
    if (cached) {
      return cached.unit;
    }
    throw error;
  });
}

// A sign-out: the next person's server may use another unit.
function forget(store) {
  store.remove(KEY);
}

module.exports = { read: read, forget: forget };
