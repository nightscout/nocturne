// JSON values in localStorage, which PebbleKit JS keeps for the app across phone restarts.

function get(key) {
  var text = localStorage.getItem(key);
  if (text === null || text === undefined) {
    return null;
  }
  try {
    return JSON.parse(text);
  } catch (e) {
    return null;
  }
}

function set(key, value) {
  localStorage.setItem(key, JSON.stringify(value));
}

function remove(key) {
  localStorage.removeItem(key);
}

module.exports = { get: get, set: set, remove: remove };
