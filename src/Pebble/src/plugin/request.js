// http.js `request` for a plugin, which has `fetch` and no XMLHttpRequest. A plugin has no timers
// either: the Pebble app ends a request that takes more than 20 seconds.

var http = require('../pkjs/http');

module.exports = function request(options) {
  var headers = { Accept: 'application/json' };
  Object.keys(options.headers || {}).forEach(function (name) { headers[name] = options.headers[name]; });
  var body;
  if (options.form) {
    headers['Content-Type'] = 'application/x-www-form-urlencoded';
    body = http.formBody(options.form);
  } else if (options.json) {
    headers['Content-Type'] = 'application/json';
    body = JSON.stringify(options.json);
  }
  return fetch(options.url, { method: options.method || 'GET', headers: headers, body: body }).then(function (response) {
    return response.text().then(function (text) {
      var json = null;
      try {
        json = text ? JSON.parse(text) : null;
      } catch (e) {
        json = null;
      }
      return { status: response.status, json: json };
    });
  }, function () {
    throw new http.NetworkError('network');
  });
};
