import { afterEach, describe, expect, it, vi } from 'vitest';
import { EngineHost, answeringAdapterRequest, requestDeviceEarly } from './engine-host';
import type { WasmEngine, WasmModule } from './wasm-types';

afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

const gpu = async () => ({ webgpu: true, adapter: true, reducedMotion: false, offscreenCanvas: false });

function fakeModule(): { module: WasmModule; created: () => number } {
  let created = 0;
  const engine = {
    free: () => {},
    createInstance: () => ({}) as never,
    isLost: () => false,
    onDeviceLost: () => {},
    adapterName: () => 'fake',
    stats: () => ({ liveInstances: 0, maxLiveInstances: 4 }) as never,
    maxLiveInstances: 4,
  } satisfies Partial<WasmEngine> as unknown as WasmEngine;
  const module = {
    WatercolourEngine: {
      create: async () => {
        created += 1;
        return engine;
      },
    },
  } as unknown as WasmModule;
  return { module, created: () => created };
}

describe('EngineHost.warm (paying the boot before a pointer does)', () => {
  it('builds the engine and hands the slot straight back', async () => {
    const { module, created } = fakeModule();
    const host = new EngineHost({ loadModule: async () => module, capabilities: gpu });

    expect(await host.warm()).toBe(true);
    expect(host.ready).toBe(true);
    // A warm-up that kept its lease would spend one of the four live slots
    // on nothing, and the fourth real mark would fall back to a still.
    expect(host.refCount).toBe(0);
    expect(created()).toBe(1);
  });

  it('does not build a second engine for the first real mark', async () => {
    const { module, created } = fakeModule();
    const host = new EngineHost({ loadModule: async () => module, capabilities: gpu });
    await host.warm();
    await host.acquire();
    expect(created()).toBe(1);
    expect(host.refCount).toBe(1);
  });

  it('reports no GPU rather than throwing, because the still covers it', async () => {
    const host = new EngineHost({ loadModule: () => Promise.reject(new Error('no adapter')), capabilities: gpu });
    expect(await host.warm()).toBe(false);
    expect(host.ready).toBe(false);
    expect(host.refCount).toBe(0);
  });

  it('leaves a failed warm-up retryable', async () => {
    const loadModule = vi
      .fn<() => Promise<WasmModule>>()
      .mockRejectedValueOnce(new Error('no adapter'))
      .mockImplementation(async () => fakeModule().module);
    const host = new EngineHost({ loadModule, capabilities: gpu });

    expect(await host.warm()).toBe(false);
    expect(await host.warm()).toBe(true);
    expect(loadModule).toHaveBeenCalledTimes(2);
  });
});

describe('EngineHost.warm without a GPU', () => {
  it('asks for an adapter before fetching the module, and fetches nothing without one', async () => {
    const loadModule = vi.fn(async () => fakeModule().module);
    for (const capabilities of [
      async () => ({ webgpu: false, adapter: false, reducedMotion: false, offscreenCanvas: false }),
      async () => ({ webgpu: true, adapter: false, reducedMotion: false, offscreenCanvas: false }),
    ]) {
      const host = new EngineHost({ loadModule, capabilities });
      expect(await host.warm()).toBe(false);
      await expect(host.acquire()).rejects.toMatchObject({ code: 'WebGpuUnavailable' });
      host.release();
    }
    expect(loadModule).not.toHaveBeenCalled();
  });
});

describe('EngineHost.warmWhenIdle', () => {
  it('waits for an idle period, then warms', async () => {
    const { module, created } = fakeModule();
    let idle: (() => void) | undefined;
    vi.stubGlobal('requestIdleCallback', (cb: () => void) => void (idle = cb));
    const host = new EngineHost({ loadModule: async () => module, capabilities: gpu });

    const warmed = host.warmWhenIdle();
    await Promise.resolve();
    expect(created()).toBe(0);

    idle!();
    expect(await warmed).toBe(true);
    expect(created()).toBe(1);
    vi.unstubAllGlobals();
  });

  it('starts the idle wait only after delayMs, so the boot stays out of the first interactions', async () => {
    vi.useFakeTimers();
    const { module, created } = fakeModule();
    const asked: number[] = [];
    let idle: (() => void) | undefined;
    vi.stubGlobal('requestIdleCallback', (cb: () => void, options: { timeout: number }) => {
      asked.push(options.timeout);
      idle = cb;
    });
    const host = new EngineHost({ loadModule: async () => module, capabilities: gpu });

    const warmed = host.warmWhenIdle(500, { delayMs: 4000 });
    await vi.advanceTimersByTimeAsync(3999);
    expect(asked).toEqual([]);
    await vi.advanceTimersByTimeAsync(1);
    expect(asked).toEqual([500]);
    expect(created()).toBe(0);

    idle!();
    expect(await warmed).toBe(true);
    expect(created()).toBe(1);
  });
});

describe('EngineHost.booting', () => {
  function deferredModule() {
    let resolve!: (module: WasmModule) => void;
    let reject!: (error: Error) => void;
    const pending = new Promise<WasmModule>((res, rej) => {
      resolve = res;
      reject = rej;
    });
    return { loadModule: () => pending, resolve, reject };
  }
  const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

  it('is null with no boot in progress, and whenNotBooting resolves at once', async () => {
    const host = new EngineHost({ loadModule: async () => fakeModule().module, capabilities: gpu });
    expect(host.booting).toBeNull();
    await host.whenNotBooting();
  });

  it('holds a promise from the first acquire until the engine is created', async () => {
    const deferred = deferredModule();
    const host = new EngineHost({ loadModule: deferred.loadModule, capabilities: gpu });
    const lease = host.acquire();
    expect(host.booting).not.toBeNull();
    let waited = false;
    const wait = host.whenNotBooting().then(() => (waited = true));
    await settle();
    expect(waited).toBe(false);

    deferred.resolve(fakeModule().module);
    await lease;
    await wait;
    expect(host.booting).toBeNull();
    host.acquire();
    expect(host.booting).toBeNull();
  });

  it('resolves rather than rejects when the boot fails, and clears', async () => {
    const deferred = deferredModule();
    const host = new EngineHost({ loadModule: deferred.loadModule, capabilities: gpu });
    const lease = host.acquire().catch(() => 'failed');
    const booting = host.booting!;
    deferred.reject(new Error('no device'));
    expect(await lease).toBe('failed');
    await expect(booting).resolves.toBeUndefined();
    await host.whenNotBooting();
    expect(host.booting).toBeNull();
  });

  it('waits through a boot that starts while it is waiting', async () => {
    const first = deferredModule();
    const second = deferredModule();
    const loadModule = vi.fn<() => Promise<WasmModule>>().mockImplementationOnce(first.loadModule).mockImplementationOnce(second.loadModule);
    const host = new EngineHost({ loadModule, capabilities: gpu });
    void host.acquire().catch(() => void host.acquire());
    let waited = false;
    const wait = host.whenNotBooting().then(() => (waited = true));
    first.reject(new Error('lost'));
    await settle();
    expect(loadModule).toHaveBeenCalledTimes(2);
    expect(waited).toBe(false);
    second.resolve(fakeModule().module);
    await wait;
    expect(waited).toBe(true);
  });
});

describe('EngineHost.onReady', () => {
  const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

  it('tells a listener once a boot has made the engine ready, with no boot left in progress', async () => {
    const host = new EngineHost({ loadModule: async () => fakeModule().module, capabilities: gpu });
    const seen: [boolean, boolean][] = [];
    host.onReady(() => seen.push([host.ready, host.booting === null]));

    await host.warm();
    await settle();

    expect(seen).toEqual([[true, true]]);
  });

  it('stays quiet when the boot fails', async () => {
    const host = new EngineHost({ loadModule: () => Promise.reject(new Error('no device')), capabilities: gpu });
    const listener = vi.fn();
    host.onReady(listener);

    await host.warm();
    await settle();

    expect(listener).not.toHaveBeenCalled();
  });

  it('stops telling a listener that unsubscribed', async () => {
    const host = new EngineHost({ loadModule: async () => fakeModule().module, capabilities: gpu });
    const listener = vi.fn();
    host.onReady(listener)();

    await host.warm();
    await settle();

    expect(listener).not.toHaveBeenCalled();
  });
});

describe('EngineHost.stillTurn', () => {
  it('hands out one turn at a time, in the order asked', async () => {
    const host = new EngineHost();
    const order: string[] = [];
    const first = host.stillTurn().then((end) => {
      order.push('first');
      return end;
    });
    const second = host.stillTurn().then((end) => {
      order.push('second');
      end();
    });

    const endFirst = await first;
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(order).toEqual(['first']);

    endFirst();
    await second;
    expect(order).toEqual(['first', 'second']);
  });
});

describe('the adapter the capability probe was handed', () => {
  function stubGpu() {
    const asked: unknown[] = [];
    const gpu = {
      requestAdapter: (options?: unknown) => {
        asked.push(options);
        return Promise.resolve('fresh adapter');
      },
    };
    vi.stubGlobal('navigator', { gpu });
    return { gpu, asked };
  }

  it('answers the engine`s own request, once, and then gets out of the way', async () => {
    const { gpu, asked } = stubGpu();
    const own = gpu.requestAdapter;
    const got: unknown[] = [];
    const engine = await answeringAdapterRequest('probed adapter', async () => {
      got.push(await (navigator as unknown as { gpu: typeof gpu }).gpu.requestAdapter({ powerPreference: 'high-performance' }));
      got.push(await (navigator as unknown as { gpu: typeof gpu }).gpu.requestAdapter());
      return 'engine';
    });
    expect(engine).toBe('engine');
    expect(got).toEqual(['probed adapter', 'fresh adapter']);
    expect(asked).toEqual([undefined]);
    expect(gpu.requestAdapter).toBe(own);
    vi.unstubAllGlobals();
  });

  it('puts the browser`s method back when the engine fails', async () => {
    const { gpu } = stubGpu();
    const own = gpu.requestAdapter;
    await expect(answeringAdapterRequest('probed adapter', () => Promise.reject(new Error('no device')))).rejects.toThrow('no device');
    expect(gpu.requestAdapter).toBe(own);
    vi.unstubAllGlobals();
  });

  it('is handed to the engine the host creates', async () => {
    const browser = stubGpu().gpu;
    const seen: unknown[] = [];
    const { module } = fakeModule();
    const create = module.WatercolourEngine.create;
    module.WatercolourEngine.create = async () => {
      seen.push(await browser.requestAdapter());
      return create();
    };
    let adapter: unknown = 'probed adapter';
    const host = new EngineHost({
      loadModule: async () => module,
      capabilities: gpu,
      probedAdapter: () => {
        const a = adapter;
        adapter = undefined;
        return a;
      },
    });
    await host.acquire();
    expect(seen).toEqual(['probed adapter']);
    vi.unstubAllGlobals();
  });
});

describe('EngineHost boot (stages overlapped)', () => {
  it('fetches the module while the adapter is still being asked for, where WebGPU exists', async () => {
    const order: string[] = [];
    let answer!: (value: { webgpu: boolean; adapter: boolean; reducedMotion: boolean; offscreenCanvas: boolean }) => void;
    const host = new EngineHost({
      webgpuPresent: () => true,
      loadModule: async () => {
        order.push('module');
        return fakeModule().module;
      },
      capabilities: () => {
        order.push('adapter');
        return new Promise((resolve) => (answer = resolve));
      },
    });
    const warmed = host.warm();
    await Promise.resolve();
    expect(order).toEqual(['module', 'adapter']);
    answer(await gpu());
    expect(await warmed).toBe(true);
    expect(order).toEqual(['module', 'adapter']);
  });

  it('reports no GPU when the adapter is refused, though the module was fetched', async () => {
    const loadModule = vi.fn(async () => fakeModule().module);
    const host = new EngineHost({
      webgpuPresent: () => true,
      loadModule,
      capabilities: async () => ({ webgpu: true, adapter: false, reducedMotion: false, offscreenCanvas: false }),
    });
    expect(await host.warm()).toBe(false);
    expect(loadModule).toHaveBeenCalledTimes(1);
  });

  it('does not report a module that fails to load as unhandled when the adapter is refused first', async () => {
    const host = new EngineHost({
      webgpuPresent: () => true,
      loadModule: () => Promise.reject(new Error('offline')),
      capabilities: async () => ({ webgpu: true, adapter: false, reducedMotion: false, offscreenCanvas: false }),
    });
    await expect(host.acquire()).rejects.toMatchObject({ code: 'WebGpuUnavailable' });
  });

  it('asks the probed adapter for the device before the module has loaded', async () => {
    vi.stubGlobal('navigator', { gpu: { requestAdapter: () => Promise.resolve('fresh adapter') } });
    const order: string[] = [];
    const requestDevice = vi.fn((descriptor?: object) => {
      order.push('device');
      void descriptor;
      return Promise.resolve('device');
    });
    const adapter = { requestDevice, features: { has: (name: string) => name === 'timestamp-query' } };
    const { module } = fakeModule();
    const create = module.WatercolourEngine.create;
    const got: unknown[] = [];
    module.WatercolourEngine.create = async () => {
      const own = (await (navigator as unknown as { gpu: { requestAdapter(): Promise<typeof adapter> } }).gpu.requestAdapter());
      got.push(await own.requestDevice({ label: 'engine' }));
      return create();
    };
    const host = new EngineHost({
      capabilities: gpu,
      probedAdapter: () => adapter,
      loadModule: async () => {
        order.push('module');
        return module;
      },
    });
    await host.acquire();
    expect(order).toEqual(['device', 'module']);
    expect(got).toEqual(['device']);
    expect(requestDevice).toHaveBeenCalledTimes(1);
    expect(requestDevice).toHaveBeenCalledWith({ label: 'water-ui', requiredFeatures: ['timestamp-query'] });
    // The adapter's own method is back once the engine has its device.
    expect(Object.prototype.hasOwnProperty.call(adapter, 'requestDevice')).toBe(true);
    expect(adapter.requestDevice).toBe(requestDevice);
  });
});

describe('requestDeviceEarly', () => {
  afterEach(() => {
    delete (globalThis as { __waterUiBoot?: unknown }).__waterUiBoot;
  });

  it('asks for no feature the adapter lacks, and nothing of no adapter', async () => {
    const requestDevice = vi.fn(() => Promise.resolve('device'));
    expect(await requestDeviceEarly({ requestDevice, features: { has: () => false } })).toBe('device');
    expect(requestDevice).toHaveBeenCalledWith({ label: 'water-ui', requiredFeatures: [] });
    expect(requestDeviceEarly(undefined)).toBeUndefined();
    expect(requestDeviceEarly({})).toBeUndefined();
  });

  it('hands over the device the early script already asked that adapter for, once', async () => {
    const requestDevice = vi.fn(() => Promise.resolve('late device'));
    const adapter = { requestDevice, features: { has: () => false } };
    (globalThis as { __waterUiBoot?: unknown }).__waterUiBoot = { adapter: Promise.resolve(adapter), device: Promise.resolve('early device') };
    expect(await requestDeviceEarly(adapter)).toBe('early device');
    expect(requestDevice).not.toHaveBeenCalled();
    expect(await requestDeviceEarly(adapter)).toBe('late device');
  });

  it('asks itself when the early script`s adapter is another one, or its device failed', async () => {
    const requestDevice = vi.fn(() => Promise.resolve('late device'));
    const adapter = { requestDevice, features: { has: () => false } };
    (globalThis as { __waterUiBoot?: unknown }).__waterUiBoot = { adapter: Promise.resolve({}), device: Promise.resolve('early device') };
    expect(await requestDeviceEarly(adapter)).toBe('late device');
    const failed = Promise.reject(new Error('refused'));
    failed.catch(() => {});
    (globalThis as { __waterUiBoot?: unknown }).__waterUiBoot = { adapter: Promise.resolve(adapter), device: failed };
    expect(await requestDeviceEarly(adapter)).toBe('late device');
  });
});
