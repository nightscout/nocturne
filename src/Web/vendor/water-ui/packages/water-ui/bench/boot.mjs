#!/usr/bin/env node
// Engine boot probe: where the time between mount and the first live frame goes.
//
//   pnpm --filter water-ui build:wasm
//   node bench/boot.mjs [--scenario wash] [--repeats 5] [--cpu 1] [--headed] [--build] [--dist dir] [--json out.json]
//   node bench/boot.mjs --sequence --headed     # cold, warm navigation and warm relaunch on one profile
//
// `--dist` builds into and serves another directory, so two engine builds can be probed in turn.
//
// Each repeat is a fresh Chrome profile, so Dawn's shader cache is cold. The page is the bench
// scenario page; every WebGPU creation call is timed from an init script (a synchronous create
// by its call, an async one by its promise), and a requestAnimationFrame loop running from page
// start records frame gaps: a boot that stalls presentation shows as a gap, whether the main
// thread was busy (long tasks) or only the GPU process was.

import { createRequire } from 'node:module';
import { existsSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const require = createRequire(join(resolve(here, '..'), 'package.json'));
const { chromium } = require('@playwright/test');

const opts = { scenario: 'wash', repeats: 5, cpu: 1, headed: false, build: false, json: undefined, dist: undefined, sequence: false, query: '', page: '' };
const argv = process.argv.slice(2);
for (let i = 0; i < argv.length; i++) {
  const a = argv[i];
  if (a === '--') continue;
  else if (a === '--scenario') opts.scenario = argv[++i];
  else if (a === '--repeats') opts.repeats = Number(argv[++i]);
  else if (a === '--cpu') opts.cpu = Number(argv[++i]);
  else if (a === '--headed') opts.headed = true;
  else if (a === '--build') opts.build = true;
  else if (a === '--json') opts.json = resolve(argv[++i]);
  else if (a === '--dist') opts.dist = resolve(argv[++i]);
  else if (a === '--sequence') opts.sequence = true;
  else if (a === '--query') opts.query = argv[++i];
  else if (a === '--page') opts.page = argv[++i];
  else throw new Error(`unknown option ${a}`);
}

const PROBE = () => {
  const now = () => performance.now();
  const P = (window.__boot = { calls: [], frames: [], longtasks: [], firstPresentAt: undefined });
  const span = (name, t0, sync) => {
    const entry = { name, t0, sync, t1: undefined };
    P.calls.push(entry);
    return entry;
  };
  const wrap = (proto, name, label = name) => {
    const orig = proto && proto[name];
    if (typeof orig !== 'function') return;
    proto[name] = function (...a) {
      const t0 = now();
      const r = orig.apply(this, a);
      const entry = span(label, t0, now() - t0);
      entry.label = a[0] && a[0].label;
      if (r && typeof r.then === 'function') {
        const done = () => (entry.t1 = now());
        r.then(done, done);
      }
      return r;
    };
  };
  try {
    new PerformanceObserver((l) => l.getEntries().forEach((e) => P.longtasks.push({ s: e.startTime, d: e.duration }))).observe({
      type: 'longtask',
      buffered: true,
    });
  } catch {}
  const tick = (t) => {
    P.frames.push(t);
    requestAnimationFrame(tick);
  };
  requestAnimationFrame(tick);
  if (typeof GPUDevice === 'undefined' || !navigator.gpu) return;
  wrap(Object.getPrototypeOf(navigator.gpu), 'requestAdapter');
  wrap(GPUAdapter.prototype, 'requestDevice');
  for (const n of [
    'createShaderModule',
    'createBindGroupLayout',
    'createPipelineLayout',
    'createComputePipeline',
    'createRenderPipeline',
    'createComputePipelineAsync',
    'createRenderPipelineAsync',
    'popErrorScope',
  ])
    wrap(GPUDevice.prototype, n);
  const gct = GPUCanvasContext.prototype.getCurrentTexture;
  GPUCanvasContext.prototype.getCurrentTexture = function (...a) {
    if (P.firstPresentAt === undefined) P.firstPresentAt = now();
    return gct.apply(this, a);
  };
};

const DUMP = () => ({
  ...window.__boot,
  resources: performance
    .getEntriesByType('resource')
    .filter((r) => /\.wasm|water_ui/.test(r.name))
    .map((r) => ({ name: r.name.split('/').pop(), start: r.startTime, end: r.responseEnd, transfer: r.transferSize })),
  marks: Object.fromEntries(performance.getEntriesByType('mark').map((m) => [m.name, m.startTime])),
  bench: window.__bench && { mountAt: window.__bench.mountAt, firstReadyAt: window.__bench.firstReadyAt, readyAt: window.__bench.readyAt },
  initMs: (() => {
    try {
      return window.__benchEngineStats?.()?.initMs;
    } catch {
      return undefined;
    }
  })(),
});

const median = (xs) => {
  const s = xs.filter(Number.isFinite).sort((a, b) => a - b);
  if (!s.length) return NaN;
  const m = s.length >> 1;
  return s.length % 2 ? s[m] : (s[m - 1] + s[m]) / 2;
};

function analyse(d) {
  const first = (name) => d.calls.find((c) => c.name === name);
  const all = (...names) => d.calls.filter((c) => names.includes(c.name));
  const sum = (xs) => xs.reduce((s, x) => s + x, 0);
  const adapter = first('requestAdapter');
  const device = first('requestDevice');
  const syncs = all('createComputePipeline', 'createRenderPipeline');
  const ready = d.marks['watercolour:engine-ready'];
  const mount = d.bench?.mountAt ?? 0;
  // The engine's own creates start once the first tier's async compiles have resolved; async
  // requests made after that point are the deferred tier.
  const firstSync = syncs.length ? Math.min(...syncs.map((c) => c.t0)) : ready;
  const asyncs = all('createComputePipelineAsync', 'createRenderPipelineAsync');
  const tier1 = asyncs.filter((c) => c.t0 < firstSync);
  const deferred = asyncs.filter((c) => c.t0 >= firstSync);
  const tier1Start = tier1.length ? Math.min(...tier1.map((c) => c.t0)) : firstSync;
  const tier1End = tier1.length ? Math.max(...tier1.map((c) => c.t1 ?? NaN)) : firstSync;
  const deferredEnd = deferred.length ? Math.max(...deferred.map((c) => c.t1 ?? NaN)) : NaN;
  const present = d.firstPresentAt;
  const gapIn = (a, b) => {
    let worst = 0;
    for (let i = 1; i < d.frames.length; i++) if (d.frames[i] >= a && d.frames[i - 1] <= b) worst = Math.max(worst, d.frames[i] - d.frames[i - 1]);
    return worst;
  };
  const bootStart = adapter?.t0 ?? mount;
  const tasks = d.longtasks.filter((t) => t.s + t.d >= bootStart && t.s <= present);
  const initTasks = d.longtasks.filter((t) => t.s + t.d >= (device?.t0 ?? bootStart) && t.s < ready - 1);
  const wasmRes = (d.resources ?? []).find((r) => /\.wasm/.test(r.name));
  return {
    atMount: mount,
    atAdapterStart: adapter?.t0 ?? NaN,
    atAdapterEnd: adapter?.t1 ?? NaN,
    atWasmFetchStart: wasmRes?.start ?? NaN,
    atWasmFetchEnd: wasmRes?.end ?? NaN,
    atModuleLoaded: d.marks['watercolour:module-loaded'] ?? NaN,
    atDeviceStart: device?.t0 ?? NaN,
    atDeviceEnd: device?.t1 ?? NaN,
    atTier1End: tier1End,
    atEngineReady: ready,
    atFirstPresent: present,
    initMs: d.initMs,
    mountToEngineReady: ready - mount,
    mountToFirstPresent: present - mount,
    requestAdapter: adapter ? adapter.t1 - adapter.t0 : NaN,
    moduleLoad: (d.marks['watercolour:module-loaded'] ?? NaN) - (adapter?.t1 ?? NaN),
    requestDevice: device ? device.t1 - device.t0 : NaN,
    initLessDevice: d.initMs - (device ? device.t1 - device.t0 : 0),
    tier1Pipelines: tier1.length,
    tier1CompileWall: tier1End - tier1Start,
    syncPipelinesBeforeReady: syncs.filter((c) => c.t0 <= ready).length,
    syncCreateWall: ready - firstSync,
    readyToFirstPresent: present - ready,
    deferredPipelines: deferred.length,
    deferredDoneAfterReady: deferredEnd - ready,
    gapRequestAdapter: adapter ? gapIn(adapter.t0, adapter.t1) : NaN,
    gapRequestDevice: device ? gapIn(device.t0, device.t1) : NaN,
    gapTier1Compile: gapIn(tier1Start, tier1End),
    gapSyncCreates: gapIn(firstSync, ready),
    gapReadyToPresent: gapIn(ready, present),
    gapBootMax: gapIn(bootStart, present),
    longTasksDuringInit: initTasks.length,
    longTasks: tasks.length,
    tbt: sum(tasks.map((t) => Math.max(0, t.d - 50))),
    longTaskMax: tasks.length ? Math.max(...tasks.map((t) => t.d)) : 0,
    longTasksAfterPresent: d.longtasks.filter((t) => t.s > present).length,
    tbtAfterPresent: sum(d.longtasks.filter((t) => t.s > present).map((t) => Math.max(0, t.d - 50))),
  };
}

const CHROME_ARGS = ['--enable-unsafe-webgpu', '--enable-dawn-features=allow_unsafe_apis', '--disable-background-timer-throttling', '--disable-renderer-backgrounding', '--disable-backgrounding-occluded-windows', '--no-first-run'];
const CONTEXT = { viewport: { width: 1440, height: 6000 }, deviceScaleFactor: 2 };
const round = (run) => Object.fromEntries(Object.entries(run).map(([k, v]) => [k, Math.round(v * 10) / 10]));
const pageUrl = (base) => `${base}${opts.page}?s=${opts.scenario}${opts.query ? `&${opts.query}` : ''}`;

async function load(context, url, { cache }) {
  const page = await context.newPage();
  try {
    const cdp = await context.newCDPSession(page);
    await cdp.send('Network.enable');
    await cdp.send('Network.setCacheDisabled', { cacheDisabled: !cache });
    await cdp.send('Emulation.setCPUThrottlingRate', { rate: opts.cpu });
    await page.goto(url, { waitUntil: 'commit', timeout: 60000 });
    await page.waitForFunction(() => window.__boot?.firstPresentAt !== undefined, null, { timeout: 120000, polling: 100 });
    await page.waitForTimeout(1500);
    return await page.evaluate(DUMP);
  } finally {
    await page.close();
  }
}

function report(label, runs) {
  const keys = Object.keys(runs[0] ?? {});
  const med = Object.fromEntries(keys.map((k) => [k, Math.round(median(runs.map((r) => r[k])) * 10) / 10]));
  console.log(`\n[boot] ${label}: median of ${runs.length} (${opts.scenario}, cpu x${opts.cpu}, ${opts.headed ? 'headed' : 'headless'})`);
  for (const k of keys) {
    const xs = runs.map((r) => r[k]).filter(Number.isFinite);
    console.log(`  ${k.padEnd(26)} ${String(med[k]).padStart(8)}   [${Math.round(Math.min(...xs))}..${Math.round(Math.max(...xs))}]`);
  }
  return med;
}

// One profile directory per repeat: a first load on a fresh profile just after launch ("cold"),
// two more navigations in the same running browser with its caches ("warm-nav"), then the browser
// is closed and relaunched on the same profile ("warm-launch": disk caches, a new GPU process) and
// navigated once more ("warm-launch-nav"). Times named `at*` are from navigation start.
async function sequence(base) {
  const { mkdtempSync, rmSync } = await import('node:fs');
  const { tmpdir } = await import('node:os');
  const phases = { cold: [], 'warm-nav': [], 'warm-launch': [], 'warm-launch-nav': [] };
  const url = pageUrl(base);
  for (let i = 0; i < opts.repeats; i++) {
    const dir = mkdtempSync(join(tmpdir(), 'wc-boot-'));
    try {
      const launch = async () => {
        const context = await chromium.launchPersistentContext(dir, { channel: 'chrome', headless: !opts.headed, args: CHROME_ARGS, ...CONTEXT });
        await context.addInitScript(PROBE);
        return context;
      };
      let context = await launch();
      phases.cold.push(analyse(await load(context, url, { cache: true })));
      phases['warm-nav'].push(analyse(await load(context, url, { cache: true })));
      phases['warm-nav'].push(analyse(await load(context, url, { cache: true })));
      await context.close();
      context = await launch();
      phases['warm-launch'].push(analyse(await load(context, url, { cache: true })));
      phases['warm-launch-nav'].push(analyse(await load(context, url, { cache: true })));
      await context.close();
      console.log(`[boot] sequence ${i + 1}: first present at ${Object.entries(phases).map(([k, v]) => `${k} ${Math.round(v[v.length - 1].atFirstPresent)}`).join(', ')}`);
    } finally {
      try {
        rmSync(dir, { recursive: true, force: true });
      } catch {}
    }
  }
  const out = {};
  for (const [label, runs] of Object.entries(phases)) out[label] = { median: report(label, runs), runs };
  if (opts.json) writeFileSync(opts.json, JSON.stringify({ opts, phases: out }, null, 2));
}

async function main() {
  const { build, preview } = await import('vite');
  const configFile = join(here, 'vite.config.ts');
  const outDir = opts.dist ?? join(here, 'dist');
  if (opts.build || !existsSync(join(outDir, 'index.html'))) await build({ configFile, logLevel: 'warn', build: { outDir } });
  const server = await preview({ configFile, logLevel: 'error', build: { outDir }, preview: { port: 4189, strictPort: false, host: '127.0.0.1' } });
  const base = server.resolvedUrls?.local?.[0] ?? 'http://127.0.0.1:4189/';
  const runs = [];
  const raws = [];
  try {
    if (opts.sequence) return await sequence(base);
    for (let i = 0; i < opts.repeats; i++) {
      const browser = await chromium.launch({ channel: 'chrome', headless: !opts.headed, args: CHROME_ARGS });
      try {
        const context = await browser.newContext(CONTEXT);
        await context.addInitScript(PROBE);
        const raw = await load(context, pageUrl(base), { cache: false });
        const run = analyse(raw);
        runs.push(run);
        raws.push({ calls: raw.calls, longtasks: raw.longtasks, marks: raw.marks, bench: raw.bench, firstPresentAt: raw.firstPresentAt });
        console.log(`[boot] run ${i + 1}: ${JSON.stringify(round(run))}`);
      } finally {
        await browser.close();
      }
    }
  } finally {
    await new Promise((r) => server.httpServer.close(() => r()));
  }
  if (!runs.length) return;
  const med = report('fresh profile', runs);
  if (opts.json) writeFileSync(opts.json, JSON.stringify({ opts, median: med, runs, raw: raws }, null, 2));
}

main().catch((e) => {
  console.error(e);
  process.exit(1);
});
