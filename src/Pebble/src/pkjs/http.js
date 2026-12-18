// XMLHttpRequest as a promise. iOS runs PebbleKit JS in JavaScriptCore, where XMLHttpRequest has
// no `timeout` and handlers get only an event type, so the timeout is a timer and every result is
// read off the request itself.

var TIMEOUT_MS = 20000;

function NetworkError(message) {
  this.name = 'NetworkError';
  this.message = message;
}
NetworkError.prototype = Object.create(Error.prototype);

function formBody(fields) {
  return Object.keys(fields)
    .filter(function (key) { return fields[key] !== undefined && fields[key] !== null; })
    .map(function (key) { return encodeURIComponent(key) + '=' + encodeURIComponent(fields[key]); })
    .join('&');
}

// Resolves with { status, json } for any HTTP response; rejects with a NetworkError when no
// response arrives (offline, refused, a domain the Pebble app has not been allowed to reach).
function request(options) {
  return new Promise(function (resolve, reject) {
    var xhr = new XMLHttpRequest();
    var settled = false;
    var timer = setTimeout(function () {
      if (settled) return;
      settled = true;
      xhr.abort();
      reject(new NetworkError('timeout'));
    }, options.timeoutMs || TIMEOUT_MS);

    function finish(callback) {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      callback();
    }

    xhr.onload = function () {
      finish(function () {
        var json = null;
        try {
          json = xhr.responseText ? JSON.parse(xhr.responseText) : null;
        } catch (e) {
          json = null;
        }
        resolve({ status: xhr.status, json: json });
      });
    };
    xhr.onerror = function () {
      finish(function () { reject(new NetworkError('network')); });
    };

    xhr.open(options.method || 'GET', options.url, true);
    xhr.setRequestHeader('Accept', 'application/json');
    var headers = options.headers || {};
    Object.keys(headers).forEach(function (name) {
      xhr.setRequestHeader(name, headers[name]);
    });

    var body = null;
    if (options.form) {
      xhr.setRequestHeader('Content-Type', 'application/x-www-form-urlencoded');
      body = formBody(options.form);
    } else if (options.json) {
      xhr.setRequestHeader('Content-Type', 'application/json');
      body = JSON.stringify(options.json);
    }
    xhr.send(body);
  });
}

module.exports = {
  request: request,
  formBody: formBody,
  NetworkError: NetworkError
};
