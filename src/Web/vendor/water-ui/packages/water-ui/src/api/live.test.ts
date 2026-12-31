import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { BAKED_DETAIL } from '../types';
import { clearSharedStills } from './baked';
import { EngineHost } from './engine-host';
import { MAX_UNPRESENTED_RENDERS, type PlayerOptions, createArtworkPlayer } from './playback';
import { setPresentation } from './presentation';
import type { ArtworkRef } from './scenes';
import { Scheduler } from './scheduler';
import type { WasmModule } from './wasm-types';

/**
 * A wasm instance whose timeline is `total` ticks, run at `ticksPerSecond`,
 * recording what the host asks of it.
 */
function fakeInstance(total: number, ticksPerSecond = 25) {
  const calls: string[] = [];
  let tick = 0;
  let playing = false;
  let blending = false;
  let owed = 0;
  let idle = 0;
  const instance = {
    calls,
    /** Frames the scheduler admitted this instance to advance in. */
    advances: 0,
    get tick() {
      return tick;
    },
    attach(canvas: HTMLCanvasElement, width: number, height: number) {
      canvas.width = width;
      canvas.height = height;
    },
    resize(width: number, height: number) {
      calls.push(`resize:${width}x${height}`);
    },
    setCrop: vi.fn(),
    enableTickBlending: vi.fn(() => void (blending = true)),
    setProgressCurve() {},
    play: () => void (playing = true),
    pause: () => void (playing = false),
    advanceTicks(ticks: number) {
      tick = Math.min(total, tick + ticks);
      calls.push(`ticks:${ticks}`);
      return tick >= total;
    },
    /** At the default 25 ticks a second most 60 fps frames run no tick; a blending one still has a new frame. */
    advanceByElapsed(seconds: number) {
      instance.advances++;
      if (!playing || tick >= total) return false;
      owed += seconds * ticksPerSecond;
      const whole = Math.floor(owed);
      owed -= whole;
      const next = Math.min(total, tick + whole);
      const moved = next !== tick;
      tick = next;
      return moved || blending;
    },
    tickForProgress: (progress: number) => Math.round(progress * total),
    seekTowardsTick(target: number, ticks: number) {
      playing = false;
      if (target < tick) tick = 0;
      const from = tick;
      tick = Math.min(target, tick + ticks);
      calls.push(`seek:${target}:${ticks}`);
      return tick - from;
    },
    seekProgress(progress: number) { tick = Math.round(progress * total); playing = false; },
    reset() { tick = 0; playing = false; },
    finishImmediately() {
      calls.push('finishImmediately');
      tick = total;
    },
    goLive(rate: number, idleTicks: number) {
      calls.push(`goLive:${rate}:${idleTicks}`);
      tick = total;
      ticksPerSecond = rate;
      idle = idleTicks;
    },
    appendOperations(json: string) {
      const ops = JSON.parse(json) as { after_ticks: number; op: unknown }[];
      calls.push(`append:${JSON.stringify(ops)}`);
      total = Math.max(total, tick + 1 + Math.max(...ops.map((o) => o.after_ticks)) + idle);
      playing = true;
    },
    isFinished: () => tick >= total,
    isPlaying: () => playing && tick < total,
    progress: () => tick / total,
    render() {
      calls.push(`render@${tick}`);
      return true;
    },
    dispose: () => void calls.push('dispose'),
    simResolution: () => 96,
    totalTicks: () => total,
    ticksDue: (seconds: number) => (playing ? Math.min(total - tick, Math.floor(owed + seconds * ticksPerSecond)) : 0),
    ticksDueAtProgress: (progress: number) => Math.max(0, Math.round(progress * total) - tick),
    currentTick: () => tick,
  };
  return instance;
}

function fakeHost(...instances: ReturnType<typeof fakeInstance>[]): EngineHost {
  return timedHost({}, ...instances);
}

function timedHost(gpuTimings: { gpuTickMs?: number; gpuRenderMs?: number }, ...instances: ReturnType<typeof fakeInstance>[]): EngineHost {
  const engine = {
    createInstance: () => instances.shift(),
    onDeviceLost() {},
    stats: () => ({ liveInstances: 0, maxLiveInstances: 4, ...gpuTimings }),
    maxLiveInstances: 4,
  };
  const module = {
    default: async () => {},
    WatercolourEngine: { create: async () => engine },
    catalogueScene: () => '{"version":1}',
  } as unknown as WasmModule;
  return new EngineHost({ loadModule: async () => module, capabilities: gpu });
}

const gpu = async () => ({ webgpu: true, adapter: true, reducedMotion: false, offscreenCanvas: false });

function manualScheduler(intersectionObserver?: typeof IntersectionObserver) {
  const frames = new Map<number, (time: number) => void>();
  let clock = 0;
  let vsync = 0;
  let handle = 0;
  const scheduler = new Scheduler({
    requestAnimationFrame: (cb) => {
      frames.set(++handle, cb);
      return handle;
    },
    cancelAnimationFrame: (h) => void frames.delete(h),
    now: () => clock,
    IntersectionObserver: intersectionObserver,
  });
  return {
    scheduler,
    /** Main-thread time an engine call takes. */
    spend(ms: number) {
      clock += ms;
    },
    /** The next display frame, 16 ms after the last; later if the work before it ran past that. */
    frame() {
      vsync += 16;
      clock = Math.max(clock, vsync);
      const pending = Array.from(frames.values());
      frames.clear();
      for (const cb of pending) cb(clock);
    },
  };
}

/** Lets a player's startup run to where it waits on the scheduler. */
const idle = () => new Promise((resolve) => setTimeout(resolve, 0));

const canvas = () => ({ width: 64, height: 64, clientWidth: 64, clientHeight: 64 }) as unknown as HTMLCanvasElement;

function player(instance: ReturnType<typeof fakeInstance>, scheduler: Scheduler, options: PlayerOptions) {
  return createArtworkPlayer(canvas(), { id: 'avatar-wash', seed: 5 }, {
    width: 32,
    height: 32,
    dpr: 1,
    engineHost: fakeHost(instance),
    scheduler,
    capabilities: gpu,
    stillUntilReady: false,
    ...options,
  });
}

beforeEach(() => {
  // DEV builds list live instances on `window` for the browser audit.
  vi.stubGlobal('window', {});
});

afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe('cancelled live creation', () => {
  it('balances the lease without creating a scene after the engine await', async () => {
    let complete!: (module: WasmModule) => void;
    const module_ready = new Promise<WasmModule>(resolve => { complete = resolve; });
    const instance = fakeInstance(4);
    const create_instance = vi.fn(() => instance);
    const module = {
      default: async () => {},
      WatercolourEngine: { create: async () => ({ createInstance: create_instance, onDeviceLost() {}, stats: () => ({ liveInstances: 0, maxLiveInstances: 4 }) }) },
      catalogueScene: () => '{"version":1}',
    } as unknown as WasmModule;
    const engine_host = new EngineHost({ loadModule: () => module_ready, capabilities: gpu });
    const { scheduler } = manualScheduler();
    const live = player(instance, scheduler, { engineHost: engine_host });
    await idle();
    expect(engine_host.refCount).toBe(1);
    live.dispose();
    complete(module);
    await live.ready;
    expect(create_instance).not.toHaveBeenCalled();
    expect(engine_host.refCount).toBe(0);
    const next = player(instance, scheduler, { engineHost: engine_host });
    await next.ready;
    expect(next.state.mode).toBe('live');
    next.dispose();
    expect(engine_host.refCount).toBe(0);
  });

  it('ends a cancelled queued still turn before taking an engine lease', async () => {
    const instance = fakeInstance(4);
    const engine_host = fakeHost(instance);
    const end_turn = await engine_host.stillTurn();
    const { scheduler } = manualScheduler();
    const live = player(instance, scheduler, { engineHost: engine_host, releaseAfterFinish: true, motion: 'reduced' });
    await idle(); live.dispose(); end_turn();
    await live.ready;
    expect(engine_host.refCount).toBe(0);
    expect(instance.calls).toEqual([]);
    const next_turn = await engine_host.stillTurn();
    next_turn();
  });
});

describe('presented progress', () => {
  it('paints the requested source window into the visible backing size', async () => {
    const instance = fakeInstance(1);
    const { scheduler } = manualScheduler();
    const crop = { x: 0.2, y: 0.3, width: 0.5, height: 0.4 };
    const live = player(instance, scheduler, { width: 400, height: 150, crop });
    await live.ready;
    expect(live.state.mode).toBe('live');
    expect(instance.setCrop).toHaveBeenCalledWith(0.2, 0.3, 0.5, 0.4);
    expect(live.canvas.width).toBe(400);
    expect(live.canvas.height).toBe(150);
    expect(live.state.detail).toBe('extraLarge');
    live.dispose();
  });

  it('blends ticks only for a player that asks', async () => {
    const blended = fakeInstance(1);
    const plain = fakeInstance(1);
    const { scheduler } = manualScheduler();
    const players = [player(blended, scheduler, { blendTicks: true }), player(plain, scheduler, {})];
    await Promise.all(players.map((live) => live.ready));
    expect(blended.enableTickBlending).toHaveBeenCalled();
    expect(plain.enableTickBlending).not.toHaveBeenCalled();
    for (const live of players) live.dispose();
  });

  it('rejects a crop outside the authored painting before acquiring an engine', () => {
    const instance = fakeInstance(1);
    const { scheduler } = manualScheduler();
    expect(() => player(instance, scheduler, { crop: { x: 0.9, y: 0, width: 0.2, height: 1 } })).toThrow(TypeError);
  });

  it('allows a progress callback to dispose the player before finish', async () => {
    const instance = fakeInstance(1);
    const { scheduler, frame } = manualScheduler();
    let live: ReturnType<typeof player>;
    live = player(instance, scheduler, { onProgress: () => live.dispose() });
    await live.ready;
    const finished = vi.fn();
    live.on('finished', finished);
    instance.isFinished = () => {
      if (instance.calls.includes('dispose')) throw new Error('freed instance');
      return instance.tick >= 1;
    };
    expect(() => { for (let i = 0; i < 5; i++) frame(); }).not.toThrow();
    expect(instance.calls).toContain('dispose');
    expect(finished).not.toHaveBeenCalled();
  });

  it('crosses the coverage threshold before finishing without extra state notifications', async () => {
    const instance = fakeInstance(40);
    const { scheduler, frame } = manualScheduler();
    const progress: number[] = [];
    const live = player(instance, scheduler, { onProgress: (p) => progress.push(p) });
    await live.ready;
    const statechange = vi.fn();
    live.on('statechange', statechange);
    for (let i = 0; i < 90 && !progress.some((p) => p >= 0.67); i++) frame();
    expect(progress.some((p) => p >= 0.67 && p < 1)).toBe(true);
    expect(live.state.finished).toBe(false);
    expect(statechange).not.toHaveBeenCalled();
    live.dispose();
  });

  it('withholds progress while a swapchain frame cannot be presented', async () => {
    const instance = fakeInstance(40);
    instance.render = () => false;
    const { scheduler, frame } = manualScheduler();
    const onProgress = vi.fn();
    const live = player(instance, scheduler, { onProgress });
    await live.ready;
    for (let i = 0; i < 5; i++) frame();
    expect(onProgress).not.toHaveBeenCalled();
    instance.render = () => true;
    frame();
    expect(onProgress).toHaveBeenCalledWith(instance.tick / 40, false);
    live.dispose();
  });
});

describe('a live still under reduced motion', () => {
  it('runs its timeline a budgeted slice per frame, then presents once and lets go', async () => {
    // A tick costs 1 ms of a 10 ms budget; each call is sized from the last.
    const instance = fakeInstance(40);
    const { scheduler, frame, spend } = manualScheduler();
    const advance = instance.advanceTicks;
    instance.advanceTicks = (ticks) => (spend(ticks), advance(ticks));
    const still = player(instance, scheduler, { motion: 'reduced', releaseAfterFinish: true });
    let finished = 0;
    still.on('finished', () => (finished += 1));
    await idle();
    expect(instance.calls).toEqual([]);

    // It is let in by a frame and starts on what that frame has left.
    frame();
    await still.ready;
    expect(still.state.mode).toBe('live');
    expect(instance.calls).toEqual(['ticks:4', 'ticks:6']);
    frame();
    expect(instance.calls.slice(2)).toEqual(['ticks:8', 'ticks:2']);

    for (let i = 0; i < 10 && !instance.calls.includes('dispose'); i++) frame();

    expect(instance.calls).not.toContain('finishImmediately');
    expect(instance.calls.filter((c) => c.startsWith('render'))).toEqual(['render@40']);
    expect(instance.calls.at(-1)).toBe('dispose');
    expect(finished).toBe(1);
    expect(still.state).toMatchObject({ finished: true, released: true });
    expect((window as Window).__watercolourLive).toEqual([]);
  });

  it('hands its turn to the next still inside the frame it finished in', async () => {
    const first = fakeInstance(8);
    const second = fakeInstance(8);
    const { scheduler, frame, spend } = manualScheduler();
    for (const instance of [first, second]) {
      const advance = instance.advanceTicks;
      instance.advanceTicks = (ticks) => (spend(1), advance(ticks));
    }
    const engineHost = fakeHost(first, second);
    const options: PlayerOptions = { motion: 'reduced', releaseAfterFinish: true, engineHost };
    player(first, scheduler, options);
    const b = player(second, scheduler, options);
    await idle();

    frame();
    await b.ready;

    expect(first.calls.at(-1)).toBe('dispose');
    expect(second.calls.slice(-2)).toEqual(['render@8', 'dispose']);
    expect(b.state).toMatchObject({ finished: true, released: true });
  });

  it('leaves the next still for the next frame when the budget is spent', async () => {
    const first = fakeInstance(4);
    const second = fakeInstance(8);
    const { scheduler, frame, spend } = manualScheduler();
    const advance = first.advanceTicks;
    first.advanceTicks = (ticks) => (spend(10), advance(ticks));
    const engineHost = fakeHost(first, second);
    const options: PlayerOptions = { motion: 'reduced', releaseAfterFinish: true, engineHost };
    const a = player(first, scheduler, options);
    const b = player(second, scheduler, options);
    await idle();

    frame();
    await a.ready;
    await idle();
    expect(first.calls.at(-1)).toBe('dispose');
    expect(second.calls).toEqual([]);

    frame();
    await b.ready;
    expect(second.calls.slice(-2)).toEqual(['render@8', 'dispose']);
  });

  it('holds on to its instance until the finished frame is actually presented', async () => {
    const instance = fakeInstance(4);
    const { scheduler, frame } = manualScheduler();
    const render = instance.render;
    let swapchain = false;
    instance.render = () => (swapchain ? render() : false);
    const still = player(instance, scheduler, { motion: 'reduced', releaseAfterFinish: true });
    await idle();

    frame();
    await still.ready;
    expect(instance.calls).toEqual(['ticks:4']);
    expect(still.state.released).toBe(false);

    swapchain = true;
    frame();
    expect(instance.calls.slice(1)).toEqual(['render@4', 'dispose']);
    expect(still.state.released).toBe(true);
  });

  it('lets go of a canvas that never gets a texture, so the stills behind it run', async () => {
    const first = fakeInstance(4);
    const second = fakeInstance(4);
    first.render = () => (first.calls.push('render:none'), false);
    const { scheduler, frame } = manualScheduler();
    const engineHost = fakeHost(first, second);
    const options: PlayerOptions = { motion: 'reduced', releaseAfterFinish: true, engineHost };
    const a = player(first, scheduler, options);
    const b = player(second, scheduler, options);
    await idle();

    for (let i = 0; i < MAX_UNPRESENTED_RENDERS + 4 && !b.state.released; i++) {
      frame();
      await idle();
    }

    expect(first.calls.filter((c) => c === 'render:none')).toHaveLength(MAX_UNPRESENTED_RENDERS);
    expect(first.calls.at(-1)).toBe('dispose');
    expect(a.state.released).toBe(true);
    expect(second.calls.slice(-2)).toEqual(['render@4', 'dispose']);
    expect(b.state.released).toBe(true);
  });

  it('still finishes in one call when the host asks for it outright', async () => {
    const instance = fakeInstance(40);
    const { scheduler } = manualScheduler();
    const pinned = player(instance, scheduler, { motion: 'full', autoplay: 'never' });
    await pinned.ready;

    pinned.finishImmediately();

    expect(instance.calls).toEqual(['finishImmediately']);
    expect(pinned.state.finished).toBe(true);
  });
});

describe('a live reveal', () => {
  it('presents only the frames whose simulation moved', async () => {
    const instance = fakeInstance(8);
    const { scheduler, frame } = manualScheduler();
    const reveal = player(instance, scheduler, { motion: 'full', autoplay: 'once' });
    await reveal.ready;

    const moved: number[] = [];
    for (let i = 0; i < 40 && !reveal.state.finished; i++) {
      const before = instance.tick;
      frame();
      if (instance.tick !== before) moved.push(instance.tick);
    }

    const renders = instance.calls.filter((c) => c.startsWith('render'));
    // The first frame draws the blank sheet; after that only a moved tick does.
    expect(renders).toEqual(['render@0', ...moved.map((t) => `render@${t}`)]);
    expect(reveal.state.finished).toBe(true);
  });
});


describe('target seeking', () => {
  it('coalesces requests and catches up in bounded frames before resuming play', async () => {
    const instance = fakeInstance(100);
    const clock = manualScheduler();
    const live = player(instance, clock.scheduler, { autoplay: 'never' });
    await live.ready;
    for (let i = 1; i <= 100; i++) live.seekTo(i / 100);
    expect(instance.tick).toBe(0);
    expect(instance.calls.filter(call => call.startsWith('seek:'))).toEqual([]);
    live.seekTo(0.6);
    live.play();
    clock.frame();
    expect(instance.tick).toBeGreaterThan(0);
    expect(instance.tick).toBeLessThanOrEqual(8);
    expect(live.state.playing).toBe(false);
    for (let i = 0; i < 100 && !live.state.playing; i++) clock.frame();
    expect(instance.tick).toBe(60);
    expect(live.state.playing).toBe(true);
    expect(instance.calls.filter(call => call.startsWith('seek:')).every(call => call.startsWith('seek:60:'))).toBe(true);
    live.dispose();
  });

  it('replaces unfinished work with a backwards target and stops at that target', async () => {
    const instance = fakeInstance(100);
    const clock = manualScheduler();
    const live = player(instance, clock.scheduler, { autoplay: 'never' });
    await live.ready;
    live.seekTo(0.9);
    for (let i = 0; i < 8; i++) clock.frame();
    expect(instance.tick).toBeGreaterThan(10);
    live.seekTo(0.1);
    for (let i = 0; i < 100 && instance.tick !== 10; i++) clock.frame();
    expect(instance.tick).toBe(10);
    const calls = instance.calls.length;
    for (let i = 0; i < 5; i++) clock.frame();
    expect(instance.calls.length).toBe(calls);
    live.seekTo(0.8);
    live.dispose();
    clock.frame();
    expect(instance.calls.at(-1)).toBe('dispose');
  });

  it('tells the progress callback which presented frame shows the latest target', async () => {
    const instance = fakeInstance(100);
    const clock = manualScheduler();
    const presented: Array<[number, boolean]> = [];
    const live = player(instance, clock.scheduler, { autoplay: 'never', onProgress: (progress, seeking) => presented.push([progress, seeking]) });
    await live.ready;
    clock.frame();
    presented.length = 0;
    live.seekTo(0.6);
    for (let i = 0; i < 100 && presented.at(-1)?.[1] !== false; i++) clock.frame();
    expect(presented.at(-1)).toEqual([0.6, false]);
    expect(presented.length).toBeGreaterThan(1);
    expect(presented.slice(0, -1).every(([, seeking]) => seeking)).toBe(true);
    live.dispose();
  });

  it('holds play after a seek until the target frame is presented', async () => {
    const instance = fakeInstance(100);
    const render = vi.spyOn(instance, 'render').mockReturnValue(false);
    const clock = manualScheduler();
    const live = player(instance, clock.scheduler, { autoplay: 'never' });
    await live.ready;
    live.seekTo(0.1);
    live.play();
    for (let i = 0; i < 10; i++) clock.frame();
    expect(instance.tick).toBe(10);
    expect(live.state).toMatchObject({ seeking: true, playing: false });
    render.mockReturnValue(true);
    clock.frame();
    expect(instance.tick).toBe(10);
    expect(live.state).toMatchObject({ seeking: false, playing: true });
    for (let i = 0; i < 10; i++) clock.frame();
    expect(instance.tick).toBeGreaterThan(10);
    live.dispose();
  });

  it('keeps a seek pending until a frame can actually be presented', async () => {
    const instance = fakeInstance(100);
    const render = vi.spyOn(instance, 'render').mockReturnValue(false);
    const clock = manualScheduler();
    const live = player(instance, clock.scheduler, { autoplay: 'never' });
    await live.ready;
    live.seekTo(0.1);
    for (let i = 0; i < MAX_UNPRESENTED_RENDERS + 10; i++) clock.frame();
    expect(instance.tick).toBe(10);
    expect(live.state.seeking).toBe(true);
    render.mockReturnValue(true);
    clock.frame();
    expect(live.state.seeking).toBe(false);
    live.dispose();
  });

  it('does not read a freed instance after a seek fault with easing', async () => {
    const instance = fakeInstance(100);
    vi.spyOn(instance, 'seekTowardsTick').mockImplementation(() => { throw new Error('seek failed'); });
    const progress = vi.spyOn(instance, 'progress').mockImplementation(() => {
      if (instance.calls.includes('dispose')) throw new Error('freed instance');
      return 0;
    });
    const clock = manualScheduler();
    const live = player(instance, clock.scheduler, { autoplay: 'never', easing: t => t });
    await live.ready;
    live.seekTo(0.5);
    progress.mockClear();
    expect(() => clock.frame()).not.toThrow();
    expect(instance.calls).toContain('dispose');
    expect(progress).not.toHaveBeenCalled();
    live.dispose();
  });

  it('lets immediate seek, reset and finish replace queued work', async () => {
    const instance = fakeInstance(100);
    const clock = manualScheduler();
    const live = player(instance, clock.scheduler, { autoplay: 'never' });
    await live.ready;
    live.seekTo(0.9); live.seek(0.2); clock.frame();
    expect(instance.tick).toBe(20);
    live.seekTo(0.9); live.reset(); clock.frame();
    expect(instance.tick).toBe(0);
    live.seekTo(0.2); live.finishImmediately(); clock.frame();
    expect(instance.tick).toBe(100);
    live.dispose();
  });
});

describe('a live session', () => {
  const clock = { ticksPerSecond: 30, idleTicks: 60 };
  const ops = [{ afterTicks: 0, op: 'clear_mask' }, { afterTicks: 4, op: { dry: { rate: 2 } } }];
  const goneLive = (instance: ReturnType<typeof fakeInstance>) => instance.calls.filter((call) => call.startsWith('goLive'));
  const appended = (instance: ReturnType<typeof fakeInstance>) => instance.calls.filter((call) => call.startsWith('append'));

  it('goes live once, then appends each paint in the engine format and plays', async () => {
    const instance = fakeInstance(20);
    const frames = manualScheduler();
    const live = player(instance, frames.scheduler, { autoplay: 'never' });
    await live.ready;
    live.finishImmediately();
    live.paint(ops, clock);
    live.paint(ops.slice(0, 1), clock);
    expect(goneLive(instance)).toEqual(['goLive:30:60']);
    expect(appended(instance)).toEqual([
      'append:[{"after_ticks":0,"op":"clear_mask"},{"after_ticks":4,"op":{"dry":{"rate":2}}}]',
      'append:[{"after_ticks":0,"op":"clear_mask"}]',
    ]);
    expect(live.state.playing).toBe(true);
    live.dispose();
  });

  it('finishes a running reveal a budgeted slice per frame before going live', async () => {
    const instance = fakeInstance(400);
    const frames = manualScheduler();
    const live = player(instance, frames.scheduler, { autoplay: 'never' });
    await live.ready;
    live.paint(ops, clock);
    expect(goneLive(instance)).toEqual([]);
    for (let i = 0; i < 200 && goneLive(instance).length === 0; i++) frames.frame();
    const slices = instance.calls.slice(0, instance.calls.indexOf('goLive:30:60')).filter((call) => call.startsWith('ticks:'));
    expect(slices.length).toBeGreaterThan(1);
    expect(instance.calls).not.toContain('finishImmediately');
    expect(appended(instance)).toHaveLength(1);
    expect(live.state.playing).toBe(true);
    live.dispose();
  });

  it('runs what was painted to its end when finished outright, as reduced motion does', async () => {
    const instance = fakeInstance(400);
    const frames = manualScheduler();
    const live = player(instance, frames.scheduler, { autoplay: 'never' });
    await live.ready;
    live.paint(ops, clock);
    live.finishImmediately();
    expect(instance.calls.filter((call) => /^(goLive|append|finishImmediately)/.test(call)).map((call) => call.split(':')[0])).toEqual([
      'goLive',
      'append',
      'finishImmediately',
    ]);
    expect(live.state.finished).toBe(true);
    expect(live.state.playing).toBe(false);
    live.dispose();
  });

  it('runs on its own clock until it stops, and a later paint starts it again', async () => {
    const instance = fakeInstance(20);
    const frames = manualScheduler();
    const finished = vi.fn();
    const live = player(instance, frames.scheduler, { autoplay: 'never', easing: (t) => t * t });
    await live.ready;
    live.finishImmediately();
    live.on('finished', finished);
    live.paint(ops, clock);
    for (let i = 0; i < 400 && live.state.playing; i++) frames.frame();
    expect(instance.tick).toBe(20 + 1 + 4 + 60);
    expect(live.state.playing).toBe(false);
    expect(finished).toHaveBeenCalledTimes(1);
    live.paint(ops, clock);
    frames.frame();
    expect(live.state.playing).toBe(true);
    live.dispose();
  });

  it('ignores seeks and resets once live', async () => {
    const instance = fakeInstance(20);
    const frames = manualScheduler();
    const live = player(instance, frames.scheduler, { autoplay: 'never' });
    await live.ready;
    live.finishImmediately();
    live.paint(ops, clock);
    const tick = instance.tick;
    live.seekTo(0.2);
    live.seek(0);
    live.reset();
    frames.frame();
    expect(instance.calls.some((call) => call.startsWith('seek'))).toBe(false);
    expect(instance.tick).toBeGreaterThanOrEqual(tick);
    live.dispose();
  });

  it('keeps the instance through every stop, even for a player that lets go of a finished reveal', async () => {
    const instance = fakeInstance(40);
    const frames = manualScheduler();
    const live = player(instance, frames.scheduler, { releaseAfterFinish: true });
    await live.ready;
    live.paint(ops, clock);
    for (let i = 0; i < 400 && (goneLive(instance).length === 0 || live.state.playing); i++) frames.frame();
    frames.frame();
    expect(goneLive(instance)).toHaveLength(1);
    expect(live.state.released).toBe(false);
    expect(instance.calls).not.toContain('dispose');
    live.dispose();
  });
});

describe('GPU reservation', () => {
  it('admits two playing reveals every frame when the ticks they run fit the budget', async () => {
    const reveals = [fakeInstance(1000), fakeInstance(1000)];
    const { scheduler, frame } = manualScheduler();
    const timings = { gpuTickMs: 1, gpuRenderMs: 2 };
    const players = reveals.map((instance) => player(instance, scheduler, { engineHost: timedHost(timings, instance) }));
    await Promise.all(players.map((live) => live.ready));
    for (let i = 0; i < 30; i++) frame();
    expect(reveals.map((instance) => instance.advances)).toEqual([30, 30]);
    for (const live of players) live.dispose();
  });

  it('does not let blend-only frames of one blended reveal crowd out the ticks of another', async () => {
    const reveals = [fakeInstance(1000, 1), fakeInstance(1000)];
    const { scheduler, frame } = manualScheduler();
    const timings = { gpuTickMs: 1, gpuRenderMs: 6 };
    const players = reveals.map((instance) =>
      player(instance, scheduler, { blendTicks: true, engineHost: timedHost(timings, instance) }),
    );
    await Promise.all(players.map((live) => live.ready));
    frame();
    for (const instance of reveals) instance.advances = 0;
    for (let i = 0; i < 30; i++) frame();
    expect(reveals.map((instance) => instance.advances)).toEqual([30, 30]);
    for (const live of players) live.dispose();
  });
});

describe('a still-first player its host drives', () => {
  const noopContext = new Proxy({}, { get: () => () => {}, set: () => true });

  /** A frame's canvases in DOM order, as `after` and `remove` leave them. */
  function frameOf() {
    const canvases: HTMLCanvasElement[] = [];
    const make = (css: string): HTMLCanvasElement => {
      let cssText = css;
      const style = {
        visibility: '',
        get cssText() {
          return cssText;
        },
        set cssText(value: string) {
          cssText = value;
          style.visibility = '';
        },
      };
      const element = {
        width: 64,
        height: 64,
        clientWidth: 64,
        clientHeight: 64,
        style,
        getContext: () => noopContext,
        cloneNode: () => make(cssText),
        after: (next: HTMLCanvasElement) => canvases.splice(canvases.indexOf(element) + 1, 0, next),
        remove: () => {
          const at = canvases.indexOf(element);
          if (at >= 0) canvases.splice(at, 1);
        },
      } as unknown as HTMLCanvasElement;
      return element;
    };
    const still = make('width: 32px; height: 32px;');
    canvases.push(still);
    return { still, canvases };
  }

  function coldHost(instance: ReturnType<typeof fakeInstance>, createInstance: () => unknown = () => instance, liveInstances = 0) {
    const scenes: unknown[][] = [];
    const engine = {
      createInstance,
      onDeviceLost() {},
      stats: () => ({ liveInstances, maxLiveInstances: 4 }),
      maxLiveInstances: 4,
    };
    const module = {
      default: async () => {},
      WatercolourEngine: { create: async () => engine },
      catalogueScene: (...args: unknown[]) => (scenes.push(args), '{"version":1}'),
    } as unknown as WasmModule;
    return { host: new EngineHost({ loadModule: async () => module, capabilities: gpu }), scenes };
  }

  function drivenPlayer(canvas: HTMLCanvasElement, host: EngineHost, scheduler: Scheduler, options: PlayerOptions = {}) {
    return createArtworkPlayer(canvas, { id: 'plug' }, {
      width: 32,
      height: 32,
      dpr: 1,
      engineHost: host,
      scheduler,
      capabilities: gpu,
      autoplay: 'never',
      releaseAfterFinish: false,
      assets: stills,
      ...options,
    });
  }

  /** Every variant named, so availability never loads the bundled asset map. */
  const stills = { final: '/plug.webp', 'final-small': '/plug-small.webp', strip: '/plug-strip.webp', manifest: '/plug.json' };

  const renders = (instance: ReturnType<typeof fakeInstance>) => instance.calls.filter((call) => call.startsWith('render@'));

  async function framesUntil(frame: () => void, done: () => boolean) {
    for (let i = 0; i < 20 && !done(); i++) {
      frame();
      await idle();
    }
  }

  beforeEach(() => {
    vi.stubGlobal('fetch', async () => new Response(new Blob([])));
    vi.stubGlobal('createImageBitmap', async () => ({ width: 128, height: 128, close() {} }));
  });

  afterEach(() => clearSharedStills());

  it('draws its still while the engine is cold', async () => {
    const instance = fakeInstance(6);
    const { host } = coldHost(instance);
    const { still, canvases } = frameOf();
    const { scheduler } = manualScheduler();

    const player = drivenPlayer(still, host, scheduler);
    await player.ready;

    expect(player.state.mode).toBe('static');
    expect(canvases).toEqual([still]);
    player.dispose();
  });

  it('goes live once the engine is ready, showing nothing until the painted frame replaces the still', async () => {
    const instance = fakeInstance(6);
    const { host, scenes } = coldHost(instance);
    const { still, canvases } = frameOf();
    const { scheduler, frame } = manualScheduler();
    const player = drivenPlayer(still, host, scheduler);
    let readies = 0;
    player.on('ready', () => readies++);
    await player.ready;
    readies = 0;

    await host.warm();
    await idle();

    const hidden = canvases[1]!;
    expect(canvases).toEqual([still, hidden]);
    expect(hidden.style.visibility).toBe('hidden');
    expect(player.canvas).toBe(still);
    expect(player.state.mode).toBe('static');

    await framesUntil(frame, () => player.state.mode === 'live');

    expect(renders(instance)).toEqual(['render@6']);
    expect(canvases).toEqual([hidden]);
    expect(hidden.style.visibility).toBe('');
    expect(hidden.style.cssText).toBe('width: 32px; height: 32px;');
    expect(player.canvas).toBe(hidden);
    expect(player.state.finished).toBe(true);
    expect(player.state.motion).toBe('full');
    expect(readies).toBe(1);
    player.dispose();
  });

  it('keeps the still in place until the painted frame is presented', async () => {
    const instance = fakeInstance(6);
    instance.render = () => {
      instance.calls.push(`render@${instance.tick}`);
      return false;
    };
    const { host } = coldHost(instance);
    const { still, canvases } = frameOf();
    const { scheduler, frame } = manualScheduler();
    const player = drivenPlayer(still, host, scheduler);
    await player.ready;
    await host.warm();
    await idle();

    await framesUntil(frame, () => renders(instance).length >= 3);

    expect(player.state.mode).toBe('static');
    expect(player.canvas).toBe(still);
    expect(canvases[0]).toBe(still);
    expect(canvases[1]!.style.visibility).toBe('hidden');
    player.dispose();
    expect(canvases).toEqual([still]);
  });

  it('paints the live frame on the seed and detail the still was baked on', async () => {
    const instance = fakeInstance(6);
    const { host, scenes } = coldHost(instance);
    const { still } = frameOf();
    const { scheduler, frame } = manualScheduler();
    const player = drivenPlayer(still, host, scheduler);
    await player.ready;
    await host.warm();
    await idle();
    await framesUntil(frame, () => player.state.mode === 'live');

    expect(scenes).toHaveLength(1);
    const [id, seed, , , detail, , simResolution] = scenes[0]!;
    expect([id, seed, detail, simResolution]).toEqual(['plug', undefined, BAKED_DETAIL, 0]);
    expect(player.state.detail).toBe(BAKED_DETAIL);
    player.dispose();
  });

  it('keeps the still when the live instance faults while it settles', async () => {
    const instance = fakeInstance(6);
    instance.advanceTicks = () => {
      throw new Error('device lost');
    };
    const { host } = coldHost(instance);
    const { still, canvases } = frameOf();
    const { scheduler, frame } = manualScheduler();
    const player = drivenPlayer(still, host, scheduler);
    const fallbacks = vi.fn();
    player.on('fallback', fallbacks);
    await player.ready;
    await host.warm();
    await idle();
    await framesUntil(frame, () => instance.calls.includes('dispose'));

    expect(instance.calls).toContain('dispose');
    expect(canvases).toEqual([still]);
    expect(player.state.mode).toBe('static');
    expect(player.canvas).toBe(still);
    expect(host.refCount).toBe(0);
    expect(fallbacks).not.toHaveBeenCalled();
    player.dispose();
  });

  it('keeps the still when the engine refuses the instance', async () => {
    const instance = fakeInstance(6);
    const { host } = coldHost(instance, () => {
      throw new Error('InstanceLimit: four already');
    });
    const { still, canvases } = frameOf();
    const { scheduler } = manualScheduler();
    const player = drivenPlayer(still, host, scheduler);
    await player.ready;
    await host.warm();
    await idle();

    expect(canvases).toEqual([still]);
    expect(player.state.mode).toBe('static');
    expect(host.refCount).toBe(0);
    player.dispose();
  });

  it.each([
    ['releases after finishing', { releaseAfterFinish: true }],
    ['plays under reduced motion', { motion: 'reduced' as const }],
  ])('keeps its still when it %s', async (_, options) => {
    const instance = fakeInstance(6);
    const { host, scenes } = coldHost(instance);
    const { still, canvases } = frameOf();
    const { scheduler, frame } = manualScheduler();
    const player = drivenPlayer(still, host, scheduler, options);
    await player.ready;
    await host.warm();
    await idle();
    await framesUntil(frame, () => false);

    expect(player.state.mode).toBe('static');
    expect(canvases).toEqual([still]);
    expect(scenes).toEqual([]);
    player.dispose();
  });

  it('drops the hidden canvas and the instance when it is disposed while settling', async () => {
    const instance = fakeInstance(600);
    const { host } = coldHost(instance);
    const { still, canvases } = frameOf();
    const { scheduler, frame, spend } = manualScheduler();
    const advance = instance.advanceTicks;
    instance.advanceTicks = (ticks) => (spend(ticks), advance(ticks));
    const player = drivenPlayer(still, host, scheduler);
    await player.ready;
    await host.warm();
    await idle();
    frame();
    expect(canvases).toHaveLength(2);
    expect(instance.tick).toBeLessThan(600);

    player.dispose();

    expect(canvases).toEqual([still]);
    expect(instance.calls).toContain('dispose');
    expect(host.refCount).toBe(0);
  });

  it('goes live at once, booting the engine, when it has a seed of its own', async () => {
    const instance = fakeInstance(6);
    const { host } = coldHost(instance);
    const { still } = frameOf();
    const { scheduler } = manualScheduler();

    const player = createArtworkPlayer(still, { id: 'plug', seed: 7 }, {
      width: 32, height: 32, dpr: 1, engineHost: host, scheduler, capabilities: gpu,
      autoplay: 'never', releaseAfterFinish: false, assets: stills,
    });
    await player.ready;

    expect(player.state.mode).toBe('live');
    player.dispose();
  });

  it('draws the still when it has a seed of its own but releases after finishing', async () => {
    const instance = fakeInstance(6);
    const { host } = coldHost(instance);
    const { still } = frameOf();
    const { scheduler } = manualScheduler();

    const player = createArtworkPlayer(still, { id: 'plug', seed: 7 }, {
      width: 32, height: 32, dpr: 1, engineHost: host, scheduler, capabilities: gpu,
      releaseAfterFinish: true, assets: stills,
    });
    await player.ready;

    expect(player.state.mode).toBe('static');
    expect(host.ready).toBe(false);
    player.dispose();
  });

  it('lets go of the live instance and keeps the still when the painted frame is never presented', async () => {
    const instance = fakeInstance(6);
    instance.render = () => {
      instance.calls.push(`render@${instance.tick}`);
      return false;
    };
    const { host } = coldHost(instance);
    const { still, canvases } = frameOf();
    const { scheduler, frame } = manualScheduler();
    const player = drivenPlayer(still, host, scheduler);
    await player.ready;
    await host.warm();
    await idle();

    for (let i = 0; i < MAX_UNPRESENTED_RENDERS + 5; i++) frame();

    expect(instance.calls).toContain('dispose');
    expect(canvases).toEqual([still]);
    expect(player.state.mode).toBe('static');
    expect(host.refCount).toBe(0);
    player.dispose();
  });

  it('resizes the settling live instance with the still', async () => {
    const instance = fakeInstance(600);
    const { host } = coldHost(instance);
    const { still } = frameOf();
    const { scheduler, spend } = manualScheduler();
    const advance = instance.advanceTicks;
    instance.advanceTicks = (ticks) => (spend(ticks), advance(ticks));
    const player = drivenPlayer(still, host, scheduler);
    await player.ready;
    await host.warm();
    await idle();

    player.resize(40, 40, 1);

    expect(instance.calls).toContain('resize:40x40');
    player.dispose();
  });

  it('takes a resize made while the live instance is being created', async () => {
    const instance = fakeInstance(6);
    const { host } = coldHost(instance);
    let release!: () => void;
    const gate = new Promise<void>((resolve) => (release = resolve));
    const acquire = host.acquire.bind(host);
    let acquires = 0;
    host.acquire = () => (++acquires === 1 ? acquire() : gate.then(acquire));
    const { still } = frameOf();
    const { scheduler } = manualScheduler();
    const player = drivenPlayer(still, host, scheduler);
    await player.ready;
    await host.warm();
    await idle();
    expect(acquires).toBe(2);

    player.resize(48, 48, 1);
    release();
    await idle();

    expect(instance.calls).toContain('resize:48x48');
    player.dispose();
  });

  it('goes live when the engine became ready while its still was being drawn', async () => {
    let decode!: () => void;
    const decoded = new Promise<void>((resolve) => (decode = resolve));
    vi.stubGlobal('createImageBitmap', async () => (await decoded, { width: 128, height: 128, close() {} }));
    const instance = fakeInstance(6);
    const { host } = coldHost(instance);
    const { still } = frameOf();
    const { scheduler, frame } = manualScheduler();
    const player = drivenPlayer(still, host, scheduler);
    await idle();
    await host.warm();
    await idle();

    decode();
    await player.ready;
    expect(player.state.mode).toBe('static');
    await idle();
    await framesUntil(frame, () => player.state.mode === 'live');

    expect(player.state.mode).toBe('live');
    player.dispose();
  });

  it('keeps the still when the engine has no live slot to spare', async () => {
    const instance = fakeInstance(6);
    const { host, scenes } = coldHost(instance, () => instance, 4);
    const { still, canvases } = frameOf();
    const { scheduler, frame } = manualScheduler();
    const player = drivenPlayer(still, host, scheduler);
    await player.ready;
    await host.warm();
    await idle();
    await framesUntil(frame, () => false);

    expect(scenes).toEqual([]);
    expect(canvases).toEqual([still]);
    expect(player.state.mode).toBe('static');
    player.dispose();
  });

  it('settles out of view, then watches the live canvas once it has replaced the still', async () => {
    const observed: Element[] = [];
    class NothingInView {
      constructor(private readonly report: (records: { isIntersecting: boolean }[]) => void) {}
      observe(element: Element) {
        observed.push(element);
        this.report([{ isIntersecting: false }]);
      }
      disconnect() {}
    }
    const instance = fakeInstance(6);
    const { host } = coldHost(instance);
    const { still } = frameOf();
    const { scheduler, frame } = manualScheduler(NothingInView as unknown as typeof IntersectionObserver);
    const player = drivenPlayer(still, host, scheduler);
    await player.ready;
    await host.warm();
    await idle();
    expect(observed).toEqual([]);

    await framesUntil(frame, () => player.state.mode === 'live');

    expect(player.state.mode).toBe('live');
    expect(observed).toEqual([player.canvas]);
    player.dispose();
  });

  /** `plug` is baked in slate alone, `tab-underline` in ember and water; no `assets`, so the bundle answers. */
  describe('asked for a palette', () => {
    const noGpu = async () => ({ webgpu: false, adapter: false, reducedMotion: false, offscreenCanvas: false });
    let fetched: string[];

    // The first import of the map outlasts `waitFor` on a slow machine.
    beforeAll(async () => void (await import('./bundled-assets')), 30_000);

    beforeEach(() => {
      fetched = [];
      vi.stubGlobal('fetch', async (url: string) => {
        fetched.push(url);
        return new Response(new Blob([]));
      });
    });

    /** Runs the player to its first backend, stepping frames for one that waits on the scheduler. */
    async function resolved(source: ArtworkRef, options: PlayerOptions = {}, warm = false, instance = fakeInstance(6)) {
      const { host, scenes } = coldHost(instance);
      if (warm) await host.warm();
      const { scheduler, frame } = manualScheduler();
      const player = createArtworkPlayer(frameOf().still, source, {
        width: 32, height: 32, dpr: 1, engineHost: host, scheduler, capabilities: gpu, ...options,
      });
      let ready = false;
      void player.ready.then(() => (ready = true));
      await vi.waitFor(() => {
        frame();
        expect(ready).toBe(true);
      });
      return { player, scenes, instance, frame };
    }

    it('draws the still in reduced motion when it is baked in that palette, the default or an extra one', async () => {
      for (const [source, dir] of [
        [{ id: 'plug' }, '/plug/slate/'],
        [{ id: 'plug', palette: 'slate' }, '/plug/slate/'],
        [{ id: 'tab-underline', palette: 'water' }, '/tab-underline/water/'],
      ] as const) {
        for (const warm of [false, true]) {
          const { player } = await resolved(source, { motion: 'reduced' }, warm);
          expect(player.state.mode).toBe('static');
          expect(fetched.at(-1)).toContain(dir);
          player.dispose();
          clearSharedStills();
        }
      }
    });

    it('renders the finished frame live in reduced motion when the still is of another palette', async () => {
      for (const releaseAfterFinish of [false, true]) {
        for (const warm of [false, true]) {
          const { player, scenes, instance, frame } = await resolved({ id: 'plug', palette: 'ember' }, { motion: 'reduced', releaseAfterFinish }, warm);
          expect(player.state.mode).toBe('live');
          expect(scenes[0]).toContain('ember');
          await framesUntil(frame, () => renders(instance).length > 0);
          expect(renders(instance)).toEqual(['render@6']);
          expect(player.state.finished).toBe(true);
          player.dispose();
        }
      }
      expect(fetched).toEqual([]);
    });

    it('goes live from a cold engine rather than draw a still of another palette', async () => {
      const { player } = await resolved({ id: 'plug', palette: 'ember' });
      expect(player.state).toMatchObject({ mode: 'live', motion: 'full' });
      expect(fetched).toEqual([]);
      player.dispose();
    });

    it('paints a customised seed in another palette live, and leaves one in the baked palette its still while the engine is cold', async () => {
      const options = { motion: 'reduced', releaseAfterFinish: true } as const;
      for (const [palette, warm, mode] of [
        [undefined, true, 'live'],
        [undefined, false, 'static'],
        ['ember', true, 'live'],
        ['ember', false, 'live'],
      ] as const) {
        const { player } = await resolved({ id: 'plug', palette, seed: 7 }, options, warm);
        expect(player.state.mode, `${palette} ${warm ? 'warm' : 'cold'}`).toBe(mode);
        player.dispose();
      }
    });

    it('draws the still of another palette where there is no GPU', async () => {
      for (const motion of ['reduced', 'auto'] as const) {
        const { player } = await resolved({ id: 'plug', palette: 'ember' }, { motion, capabilities: noGpu });
        expect(player.state.mode).toBe('static');
        expect(fetched.at(-1)).toContain('/plug/slate/final-128');
        player.dispose();
        clearSharedStills();
      }
    });

    it('replaces a painted still of another palette, and keeps it where there is no GPU', async () => {
      const options = { motion: 'reduced', releaseAfterFinish: true } as const;
      const release = vi.fn();
      const paintedStill = { kind: 'still', release } as const;

      const without = await resolved({ id: 'plug', palette: 'ember' }, { ...options, paintedStill, capabilities: noGpu });
      expect(without.player.state.mode).toBe('static');
      expect(release).not.toHaveBeenCalled();
      without.player.dispose();

      for (const each of [options, { releaseAfterFinish: true }, { autoplay: 'never' }] as const) {
        for (const warm of [false, true]) {
          const instance = fakeInstance(6);
          const shown: string[][] = [];
          release.mockImplementation(() => shown.push(renders(instance)));
          const { player, frame } = await resolved({ id: 'plug', palette: 'ember' }, { ...each, paintedStill }, warm, instance);
          expect(player.state.mode).toBe('live');
          await framesUntil(frame, () => shown.length > 0);
          // Released once, by the finished frame: the canvas is never bare.
          expect(shown).toEqual([['render@6']]);
          player.dispose();
        }
      }
      expect(fetched).toEqual([]);
    });

    it('keeps a painted still of another palette when the live frame is never presented', async () => {
      const release = vi.fn();
      const instance = fakeInstance(6);
      instance.render = () => false;
      const { player, frame } = await resolved({ id: 'plug', palette: 'ember' }, {
        motion: 'reduced', paintedStill: { kind: 'still', release },
      }, false, instance);
      for (let i = 0; i < MAX_UNPRESENTED_RENDERS + 2; i++) frame();
      expect(instance.tick).toBe(6);
      expect(release).not.toHaveBeenCalled();
      player.dispose();
    });

    it('starts a player its host drives on the finished frame, as the still it replaces was', async () => {
      const { player, instance, frame } = await resolved({ id: 'plug', palette: 'ember' }, { autoplay: 'never' });
      await framesUntil(frame, () => renders(instance).length > 0);
      expect(renders(instance)).toEqual(['render@6']);
      expect(player.state).toMatchObject({ mode: 'live', motion: 'full', finished: true });
      player.dispose();
    });

    it('trusts a base URL and an explicit still to be in the palette asked for', async () => {
      const source: ArtworkRef = { id: 'plug', palette: 'ember' };
      for (const [options, url] of [
        [{ assetBaseUrl: '/art' }, '/art/plug/ember/final-128.webp'],
        [{ assets: stills }, '/plug-small.webp'],
      ] as const) {
        const { player } = await resolved(source, { motion: 'reduced', ...options });
        expect(player.state.mode).toBe('static');
        expect(fetched.at(-1)).toBe(url);
        player.dispose();
      }
    });
  });

  describe('over a still the caller already painted', () => {
    /** Counts the contexts asked of the canvas the still sits under. */
    function contextsOf(frame: ReturnType<typeof frameOf>) {
      const getContext = vi.fn(() => noopContext);
      (frame.still as unknown as { getContext: unknown }).getContext = getContext;
      return getContext;
    }

    const painted = (kind: 'still' | 'glyph' = 'still') => ({ kind, release: vi.fn() });

    it('takes the painted still as its static rung: no lookup, fetch, decode or canvas context', async () => {
      const fetched = vi.fn(async () => new Response(new Blob([])));
      const decoded = vi.fn(async () => ({ width: 128, height: 128, close() {} }));
      vi.stubGlobal('fetch', fetched);
      vi.stubGlobal('createImageBitmap', decoded);
      const { host } = coldHost(fakeInstance(6));
      const frame = frameOf();
      const getContext = contextsOf(frame);
      const still = painted();
      const { scheduler } = manualScheduler();
      let finishes = 0;

      const player = drivenPlayer(frame.still, host, scheduler, { releaseAfterFinish: true, autoplay: 'once', paintedStill: still });
      player.on('finished', () => finishes++);
      await player.ready;
      await idle();

      expect(player.state).toMatchObject({ mode: 'static', finished: true, progress: 1 });
      expect(finishes).toBe(1);
      expect(getContext).not.toHaveBeenCalled();
      expect(fetched).not.toHaveBeenCalled();
      expect(decoded).not.toHaveBeenCalled();
      expect(still.release).not.toHaveBeenCalled();
      expect(frame.canvases).toEqual([frame.still]);
      player.dispose();
      expect(still.release).not.toHaveBeenCalled();
    });

    it('keeps the still, with the engine already up, rather than blank it for a reveal', async () => {
      const instance = fakeInstance(6);
      const { host } = coldHost(instance);
      await host.warm();
      const frame = frameOf();
      const still = painted();
      const { scheduler, frame: tick } = manualScheduler();

      const player = drivenPlayer(frame.still, host, scheduler, { releaseAfterFinish: true, autoplay: 'once', paintedStill: still });
      await player.ready;
      await framesUntil(tick, () => false);

      expect(player.state.mode).toBe('static');
      expect(instance.calls).toEqual([]);
      expect(still.release).not.toHaveBeenCalled();
      player.dispose();
    });

    it('goes live for a host that drives it, releasing the still in the task the live frame replaces it', async () => {
      const instance = fakeInstance(6);
      const { host } = coldHost(instance);
      const frame = frameOf();
      const getContext = contextsOf(frame);
      const still = painted();
      const { scheduler, frame: tick } = manualScheduler();
      const player = drivenPlayer(frame.still, host, scheduler, { paintedStill: still });
      const order: string[] = [];
      still.release.mockImplementation(() => order.push(`release:${frame.canvases.length} canvas, ${frame.canvases[0]!.style.visibility || 'visible'}`));
      await player.ready;
      player.on('ready', () => order.push(`ready:${player.state.mode}`));
      expect(player.state.mode).toBe('static');

      await host.warm();
      await idle();
      expect(frame.canvases[1]!.style.visibility).toBe('hidden');
      expect(still.release).not.toHaveBeenCalled();

      await framesUntil(tick, () => player.state.mode === 'live');

      expect(renders(instance)).toEqual(['render@6']);
      // Released once the live canvas has taken the transparent one's place, before anyone hears it is live.
      expect(order).toEqual(['release:1 canvas, visible', 'ready:live']);
      expect(frame.canvases).toEqual([player.canvas]);
      expect(getContext).not.toHaveBeenCalled();
      player.dispose();
    });

    it('goes live at once when the engine was up before it was made', async () => {
      const instance = fakeInstance(6);
      const { host } = coldHost(instance);
      await host.warm();
      const frame = frameOf();
      const still = painted();
      const { scheduler, frame: tick } = manualScheduler();
      const player = drivenPlayer(frame.still, host, scheduler, { paintedStill: still });
      await player.ready;
      expect(player.state.mode).toBe('static');

      await idle();
      await framesUntil(tick, () => player.state.mode === 'live');

      expect(player.state.mode).toBe('live');
      expect(still.release).toHaveBeenCalledOnce();
      player.dispose();
    });

    it('keeps the still when the live frame is never presented', async () => {
      const instance = fakeInstance(6);
      instance.render = () => false;
      const { host } = coldHost(instance);
      const frame = frameOf();
      const still = painted();
      const { scheduler, frame: tick } = manualScheduler();
      const player = drivenPlayer(frame.still, host, scheduler, { paintedStill: still });
      await player.ready;
      await host.warm();
      await idle();

      for (let i = 0; i < MAX_UNPRESENTED_RENDERS + 2; i++) tick();
      await idle();

      expect(player.state.mode).toBe('static');
      expect(still.release).not.toHaveBeenCalled();
      expect(frame.canvases).toEqual([frame.still]);
      player.dispose();
    });

    it('leaves a painted glyph alone, as it does one it drew', async () => {
      const instance = fakeInstance(6);
      const { host } = coldHost(instance);
      const frame = frameOf();
      const still = painted('glyph');
      const { scheduler, frame: tick } = manualScheduler();
      const player = drivenPlayer(frame.still, host, scheduler, { paintedStill: still });
      await player.ready;
      await host.warm();
      await idle();
      await framesUntil(tick, () => false);

      expect(player.state.mode).toBe('static');
      expect(instance.calls).toEqual([]);
      expect(still.release).not.toHaveBeenCalled();
      player.dispose();
    });

    it('is the result under the still presentation and for mode static', async () => {
      const { host } = coldHost(fakeInstance(6));
      const { scheduler } = manualScheduler();
      for (const [mode, presentation] of [['static', 'animated'], ['live', 'still']] as const) {
        const frame = frameOf();
        const getContext = contextsOf(frame);
        const still = painted();
        setPresentation(presentation);
        try {
          const player = drivenPlayer(frame.still, host, scheduler, { mode, paintedStill: still });
          await player.ready;
          expect(player.state.mode).toBe('static');
          expect(getContext).not.toHaveBeenCalled();
          expect(still.release).not.toHaveBeenCalled();
          player.dispose();
        } finally {
          setPresentation('animated');
        }
      }
    });

    it('releases the still when a backend that draws takes over after all', async () => {
      const instance = fakeInstance(6);
      const { host } = coldHost(instance);
      const frame = frameOf();
      const still = painted();
      const { scheduler } = manualScheduler();

      const player = drivenPlayer(frame.still, host, scheduler, { mode: 'live', paintedStill: still });
      await player.ready;

      expect(player.state.mode).toBe('live');
      expect(still.release).toHaveBeenCalledOnce();
      player.dispose();
    });
  });
});
