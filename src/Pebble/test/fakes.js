// Test doubles for the phone: a scripted HTTP server, storage, timers and the outbox.

function memoryStore(initial) {
  const values = new Map(Object.entries(initial || {}));
  return {
    get: (key) => (values.has(key) ? JSON.parse(JSON.stringify(values.get(key))) : null),
    set: (key, value) => values.set(key, JSON.parse(JSON.stringify(value))),
    remove: (key) => values.delete(key)
  };
}

// `routes` maps "METHOD path" to a response, or to a list of responses served in turn (the last
// one repeats). Every request is recorded.
function scriptedServer(routes) {
  const requests = [];
  const served = {};
  function request(options) {
    const url = new URL(options.url);
    const route = `${options.method || 'GET'} ${url.pathname}`;
    requests.push(Object.assign({ route }, options));
    const script = routes[route];
    if (!script) {
      return Promise.resolve({ status: 404, json: null });
    }
    const list = Array.isArray(script) ? script : [script];
    const index = Math.min(served[route] || 0, list.length - 1);
    served[route] = (served[route] || 0) + 1;
    const next = list[index];
    return next instanceof Error ? Promise.reject(next) : Promise.resolve(next);
  }
  return { request, requests };
}

// Timers that run only when told to.
function manualTimers() {
  let nextId = 1;
  const pending = new Map();
  return {
    schedule(callback, ms) {
      const id = nextId++;
      pending.set(id, { callback, ms });
      return id;
    },
    cancel(id) {
      pending.delete(id);
    },
    delays() {
      return [...pending.values()].map((timer) => timer.ms);
    },
    // Runs every timer due now, then lets the promises they start settle.
    async runAll() {
      const due = [...pending.entries()];
      pending.clear();
      for (const [, timer] of due) {
        timer.callback();
      }
      await settle();
    }
  };
}

function recordingOutbox() {
  const sent = [];
  return {
    sent,
    replaced: [],
    send: (message) => sent.push(message),
    replace(message) {
      this.replaced.push(sent.length);
      sent.push(message);
    }
  };
}

async function settle() {
  for (let i = 0; i < 20; i++) {
    await new Promise((resolve) => setImmediate(resolve));
  }
}

module.exports = { memoryStore, scriptedServer, manualTimers, recordingOutbox, settle };
