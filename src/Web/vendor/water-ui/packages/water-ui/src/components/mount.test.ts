import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

type CreatedOptions = {
  width: number;
  height: number;
  startFinished?: boolean;
  liveStill?: boolean;
  stillUntilReady?: boolean;
  paintedStill?: { kind: string; release(): void };
};

const created: Array<{ source: { surface?: string }; options: CreatedOptions; disposed: boolean; emit: (event: string) => void }> = [];
let released = false;
let finished = false;

vi.mock('../api/playback', () => ({
  createArtworkPlayer: (_canvas: unknown, source: { surface?: string }, options: CreatedOptions) => {
    const listeners = new Map<string, Set<() => void>>();
    const entry = {
      source,
      options,
      disposed: false,
      emit: (event: string) => listeners.get(event)?.forEach((listener) => listener()),
    };
    created.push(entry);
    return {
      on: (event: string, listener: () => void) => {
        if (!listeners.has(event)) listeners.set(event, new Set());
        listeners.get(event)!.add(listener);
        return () => listeners.get(event)!.delete(listener);
      },
      dispose: () => (entry.disposed = true),
      resize: () => {},
      get state() {
        return { released, finished };
      },
    };
  },
}));

import { setPresentation } from '../api/presentation';
import { measuredSize, mountPlayer, needsRepaint, paintsStillFirst, pinHostSurface } from './helpers';
import type { AuthoredScene } from '../api/scenes';
import type { WasmModule } from '../api/engine-host';

type Resize = (entries: Array<{ contentRect: { width: number; height: number } }>) => void;

let observed: Resize | undefined;

function fakeFrame(width: number, height: number): HTMLElement {
  const canvas = { style: {}, width: 0, height: 0 };
  return {
    getBoundingClientRect: () => ({ width, height }),
    querySelector: () => canvas,
  } as unknown as HTMLElement;
}

const canvas = { style: {}, width: 0, height: 0 } as unknown as HTMLCanvasElement;

const unmounts: Array<() => void> = [];
const mount = (...args: Parameters<typeof mountPlayer>) => void unmounts.push(mountPlayer(...args));

beforeEach(() => {
  created.length = 0;
  released = false;
  finished = false;
  observed = undefined;
  vi.stubGlobal(
    'ResizeObserver',
    class {
      constructor(callback: Resize) {
        observed = callback;
      }
      observe() {}
      disconnect() {}
    },
  );
});

afterEach(() => {
  for (const unmount of unmounts.splice(0)) unmount();
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

describe('measuredSize', () => {
  it('has no size for a box with no area', () => {
    expect(measuredSize(0, 0)).toBeUndefined();
    expect(measuredSize(160, 0)).toBeUndefined();
    expect(measuredSize(0.4, 32)).toBeUndefined();
  });

  it('rounds a real box to whole pixels', () => {
    expect(measuredSize(159.6, 32.2)).toEqual({ width: 160, height: 32 });
  });
});

describe('mountPlayer', () => {
  it('passes tick blending and the progress callback to the player', () => {
    const onProgress = vi.fn();
    mount(fakeFrame(160, 60), canvas, { scene: () => '{}', blendTicks: true, onProgress });
    expect(created[0].options).toMatchObject({ blendTicks: true, onProgress });
  });

  it('draws nothing for a generated scene under still unless asked, and leaves catalogue artwork to its asset', () => {
    mount(fakeFrame(160, 60), canvas, { scene: () => '{}' });
    mount(fakeFrame(160, 60), canvas, { scene: () => '{}', liveStill: true });
    mount(fakeFrame(160, 60), canvas, { artwork: 'tab-underline' });
    expect(created.map((entry) => entry.options.liveStill)).toEqual([false, true, undefined]);
  });

  it('runs the last ready cleanup before ready fires again for the live player a still became', () => {
    const steps: string[] = [];
    let readies = 0;
    mount(fakeFrame(36, 36), canvas, {
      artwork: 'plug',
      onReady: () => {
        const n = ++readies;
        steps.push(`ready ${n}`);
        return () => steps.push(`cleanup ${n}`);
      },
    });

    created[0].emit('ready');
    created[0].emit('ready');
    unmounts.pop()!();

    expect(steps).toEqual(['ready 1', 'cleanup 1', 'ready 2', 'cleanup 2']);
  });

  it('hands the painted still to each player until one releases it', () => {
    const release = vi.fn();
    mount(fakeFrame(36, 36), canvas, { artwork: 'plug', paintedStill: { kind: 'still', release } });
    expect(created[0].options.paintedStill?.kind).toBe('still');

    // The player is rebuilt under the new presentation, over the same still.
    setPresentation('still');
    expect(created[1].options.paintedStill?.kind).toBe('still');
    expect(release).not.toHaveBeenCalled();

    created[1].options.paintedStill!.release();
    expect(release).toHaveBeenCalledOnce();

    setPresentation('animated');
    expect(created[2].options.paintedStill).toBeUndefined();
  });

  it('passes stillUntilReady to the player', () => {
    mount(fakeFrame(36, 36), canvas, { artwork: 'avatar-wash', stillUntilReady: false });
    mount(fakeFrame(36, 36), canvas, { artwork: 'avatar-wash' });
    expect(created.map((entry) => entry.options.stillUntilReady)).toEqual([false, undefined]);
  });

  it('builds a generated scene at the measured size and repaints a released scene after resize', () => {
    vi.useFakeTimers();
    const scene = vi.fn(() => '{}');
    mount(fakeFrame(160, 60), canvas, { scene, fit: 'fill', releaseAfterFinish: true });
    const module = {} as WasmModule;
    const first = created[0].source as AuthoredScene;
    if (!('scene' in first)) throw new Error('expected a generated scene');
    first.scene(module);
    expect(scene).toHaveBeenLastCalledWith(module, 160, 60, 1);
    released = true;
    observed!([{ contentRect: { width: 320, height: 120 } }]);
    vi.advanceTimersByTime(200);
    const resized = created[1].source as AuthoredScene;
    if (!('scene' in resized)) throw new Error('expected a generated scene');
    resized.scene(module);
    expect(scene).toHaveBeenLastCalledWith(module, 320, 120, 1);
    expect(created[1].options.startFinished).toBe(true);
  });

  it('crops each painting to the window chosen for its box', () => {
    vi.useFakeTimers();
    const crop = (width: number, height: number) => ({ x: 0, y: 0, width: 1, height: height / width });
    mount(fakeFrame(400, 40), canvas, { scene: () => '{}', fit: 'fill', releaseAfterFinish: true, crop });
    expect(created[0].options).toMatchObject({ crop: { height: 0.1 } });
    released = true;
    observed!([{ contentRect: { width: 800, height: 40 } }]);
    vi.advanceTimersByTime(200);
    expect(created[1].options).toMatchObject({ crop: { height: 0.05 } });
  });

  it('creates no player while the frame has no area, then one at its first real size', () => {
    mount(fakeFrame(0, 0), canvas, { artwork: 'confirmation-background', surface: 'light' });
    expect(created).toHaveLength(0);

    observed!([{ contentRect: { width: 0, height: 0 } }]);
    expect(created).toHaveLength(0);

    observed!([{ contentRect: { width: 96, height: 32 } }]);
    expect(created).toHaveLength(1);
    expect(created[0].options.width).toBe(96);
    expect(created[0].options.height).toBe(32);
  });

  it('creates the player at once for a frame that already has area', () => {
    mount(fakeFrame(96, 32), canvas, { artwork: 'confirmation-background', surface: 'light' });
    expect(created).toHaveLength(1);
  });

  it('hands the surface it is given to the player', () => {
    mount(fakeFrame(96, 32), canvas, { artwork: 'confirmation-background', surface: 'dark' });
    expect(created[0].source.surface).toBe('dark');
  });
});

describe('a change of presentation', () => {
  afterEach(() => setPresentation('animated'));

  it('rebuilds a finished player finished, and one mid-reveal from the start', () => {
    mount(fakeFrame(64, 64), canvas, { artwork: 'avatar-wash', surface: 'light' });
    setPresentation('still');
    expect(created).toHaveLength(2);
    expect(created[0].disposed).toBe(true);
    expect(created[1].options.startFinished).toBe(false);

    finished = true;
    setPresentation('animated');
    expect(created).toHaveLength(3);
    expect(created[2].options.startFinished).toBe(true);
  });
});

describe('a released still that is resized', () => {
  it('only stretches for a small change, and paints again, finished, once a large one settles', () => {
    vi.useFakeTimers();
    mount(fakeFrame(64, 64), canvas, { artwork: 'avatar-wash', surface: 'light', releaseAfterFinish: true });
    released = true;

    observed!([{ contentRect: { width: 72, height: 72 } }]);
    vi.advanceTimersByTime(1000);
    expect(created).toHaveLength(1);

    observed!([{ contentRect: { width: 128, height: 128 } }]);
    observed!([{ contentRect: { width: 160, height: 160 } }]);
    vi.advanceTimersByTime(1000);
    expect(created).toHaveLength(2);
    expect(created[0].disposed).toBe(true);
    expect(created[1].options).toMatchObject({ width: 160, height: 160, startFinished: true });
  });

  it('asks for a repaint only past the scale threshold', () => {
    const box = { width: 64, height: 64, offsetX: 0, offsetY: 0 };
    expect(needsRepaint({ width: 64, height: 64 }, box, 1)).toBe(false);
    expect(needsRepaint({ width: 64, height: 64 }, { ...box, width: 90 }, 1)).toBe(false);
    expect(needsRepaint({ width: 64, height: 64 }, { ...box, width: 96 }, 1)).toBe(true);
    expect(needsRepaint({ width: 64, height: 64 }, box, 2)).toBe(true);
    expect(needsRepaint({ width: 128, height: 128 }, box, 1)).toBe(true);
  });
});

describe('paintsStillFirst', () => {
  it('holds for the default artwork, which draws its still while the engine is cold', () => {
    expect(paintsStillFirst({ releaseAfterFinish: true }, 'animated')).toBe(true);
    expect(paintsStillFirst({ mode: 'auto', releaseAfterFinish: false }, 'animated')).toBe(true);
    expect(paintsStillFirst({ mode: 'static', seed: 3, releaseAfterFinish: false }, 'animated')).toBe(true);
  });

  it('fails where the first thing shown is a blank sheet', () => {
    expect(paintsStillFirst({ mode: 'live', releaseAfterFinish: true }, 'animated')).toBe(false);
    expect(paintsStillFirst({ mode: 'baked', releaseAfterFinish: true }, 'animated')).toBe(false);
    expect(paintsStillFirst({ stillUntilReady: false, releaseAfterFinish: true }, 'animated')).toBe(false);
  });

  it('fails for a driven player on a seed or intensity of its own, which the still does not show', () => {
    expect(paintsStillFirst({ seed: 3, releaseAfterFinish: false }, 'animated')).toBe(false);
    expect(paintsStillFirst({ intensity: 0.4, releaseAfterFinish: false }, 'animated')).toBe(false);
    expect(paintsStillFirst({ seed: 3, releaseAfterFinish: true }, 'animated')).toBe(true);
  });

  it('holds for everything under still and nothing under off', () => {
    expect(paintsStillFirst({ mode: 'live', seed: 3, stillUntilReady: false }, 'still')).toBe(true);
    expect(paintsStillFirst({ mode: 'static' }, 'off')).toBe(false);
  });
});

describe('pinHostSurface', () => {
  it('writes the host surface to <html> while held and follows the theme', () => {
    const classes = new Set<string>();
    const dataset: Record<string, string> = {};
    let changed: (() => void) | undefined;
    vi.stubGlobal('document', {
      documentElement: { classList: { contains: (name: string) => classes.has(name) }, dataset },
    });
    vi.stubGlobal(
      'MutationObserver',
      class {
        constructor(callback: () => void) {
          changed = callback;
        }
        observe() {}
        disconnect() {
          changed = undefined;
        }
      },
    );

    const first = pinHostSurface();
    const second = pinHostSurface();
    expect(dataset.nwcSurface).toBe('light');

    classes.add('dark');
    changed!();
    expect(dataset.nwcSurface).toBe('dark');

    first();
    first();
    expect(dataset.nwcSurface).toBe('dark');
    second();
    expect(dataset.nwcSurface).toBeUndefined();
    expect(changed).toBeUndefined();
  });
});
