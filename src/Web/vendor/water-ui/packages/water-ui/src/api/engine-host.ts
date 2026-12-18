import { type Capabilities, detectCapabilities, hasEarlyDevice, takeEarlyDevice, takeProbedAdapter } from './capabilities';
import { getPresentation } from './presentation';
import { WatercolourError, toWatercolourError } from './errors';
import type { EngineStats, WasmEngine, WasmModule } from './wasm-types';

export type { EngineStats, WasmEngine, WasmInstance, WasmModule } from './wasm-types';

export interface EngineLease {
  module: WasmModule;
  engine: WasmEngine;
}

export interface EngineHostOptions {
  /** Live instances the page may run at once; the rest fall back. */
  maxLiveInstances?: number;
  /** Test seam: supplies the bindings instead of importing `../wasm`. */
  loadModule?: () => Promise<WasmModule>;
  /** Test seam: the probe asked before the module is fetched. */
  capabilities?: () => Promise<Capabilities>;
  /** Test seam: the adapter the probe was handed, taken once. */
  probedAdapter?: () => unknown;
  /**
   * Test seam: whether `navigator.gpu` exists, read synchronously. When it
   * does, the module is fetched while the adapter is being asked for.
   * Defaults to the browser's answer, or to `false` when `capabilities` is
   * supplied.
   */
  webgpuPresent?: () => boolean;
}

/** How long {@link EngineHost.warmWhenIdle} waits for an idle period before warming anyway. */
export const WARM_IDLE_TIMEOUT_MS = 3000;

export const DEFAULT_MAX_LIVE_INSTANCES = 4;

/**
 * A glob rather than a static import: `src/wasm/` is gitignored, and a
 * static `import('../wasm/…')` fails Vite's transform when the file is
 * absent. The glob is empty in that case and the host reports
 * `EngineUnavailable`, which the player answers with baked/static.
 */
const wasmGlue = import.meta.glob('../wasm/water_ui.js') as Record<string, () => Promise<WasmModule>>;

let warnedMissing = false;

async function importBindings(): Promise<WasmModule> {
  const loader = Object.values(wasmGlue)[0];
  if (!loader) {
    if (import.meta.env.DEV && !warnedMissing) {
      warnedMissing = true;
      console.warn('[watercolour] wasm bindings not built (pnpm --filter water-ui build:wasm); using baked/static artwork');
    }
    throw new WatercolourError('EngineUnavailable', 'wasm bindings are not built');
  }
  const module = await loader();
  await module.default();
  return module;
}

/**
 * One WebGPU device per page. `release` never tears the engine down: its
 * compiled pipelines cost more to rebuild than to keep.
 */
export class EngineHost {
  private lease: Promise<EngineLease> | undefined;
  private boot: Promise<void> | null = null;
  private module: WasmModule | undefined;
  private engine: WasmEngine | undefined;
  private leases = 0;
  private stillQueue: Promise<void> = Promise.resolve();
  private lostFlag = false;
  private readonly lostListeners = new Set<(message: string) => void>();
  private readonly readyListeners = new Set<() => void>();
  private maxLive: number;
  private readonly loadModule: () => Promise<WasmModule>;
  private readonly capabilities: () => Promise<Capabilities>;
  private readonly probedAdapter: () => unknown;
  private readonly webgpuPresent: () => boolean;
  /** Marks for `performance.getEntriesByName`, so hosts can time first paint against init. */
  readonly marks = { moduleLoaded: 'watercolour:module-loaded', engineReady: 'watercolour:engine-ready' };

  constructor(options: EngineHostOptions = {}) {
    this.maxLive = options.maxLiveInstances ?? DEFAULT_MAX_LIVE_INSTANCES;
    this.loadModule = options.loadModule ?? importBindings;
    this.capabilities = options.capabilities ?? detectCapabilities;
    this.probedAdapter = options.probedAdapter ?? (options.capabilities ? () => undefined : takeProbedAdapter);
    this.webgpuPresent = options.webgpuPresent ?? (options.capabilities ? () => false : browserHasWebgpu);
  }

  get lost(): boolean {
    return this.lostFlag;
  }

  get refCount(): number {
    return this.leases;
  }

  get maxLiveInstances(): number {
    return this.maxLive;
  }

  set maxLiveInstances(value: number) {
    this.maxLive = Math.max(1, Math.floor(value));
    if (this.engine) this.engine.maxLiveInstances = this.maxLive;
  }

  /** `true` once another live instance would be refused. */
  get capReached(): boolean {
    const stats = this.stats();
    return stats ? stats.liveInstances >= stats.maxLiveInstances : false;
  }

  get ready(): boolean {
    return this.engine !== undefined && !this.lostFlag;
  }

  acquire(): Promise<EngineLease> {
    if (this.lostFlag) {
      this.lease = undefined;
      this.engine = undefined;
      this.lostFlag = false;
    }
    if (!this.lease) {
      const lease = this.create().catch((error) => {
        // Not cached: a GPU process restart can make the next attempt succeed.
        this.lease = undefined;
        throw toWatercolourError(error);
      });
      const boot: Promise<void> = lease.then(
        () => {},
        () => {},
      ).then(() => {
        if (this.boot !== boot) return;
        this.boot = null;
        if (!this.ready) return;
        for (const listener of Array.from(this.readyListeners)) listener();
      });
      this.lease = lease;
      this.boot = boot;
    }
    this.leases += 1;
    return this.lease;
  }

  /**
   * The engine boot in progress, or null. It settles, always resolving, once
   * the module is loaded and the device and its pipelines are created, or the
   * attempt has failed.
   *
   * Device and pipeline creation runs in the GPU process with almost nothing
   * on the main thread, yet frame presentation stalls for its whole length
   * (measured at 800 ms on a desktop GPU), and so does any other GPU readback
   * issued in that window, such as a 2D canvas `toDataURL`.
   */
  get booting(): Promise<void> | null {
    return this.boot;
  }

  /** Resolves once no boot is in progress, including one that starts while waiting on another. */
  async whenNotBooting(): Promise<void> {
    while (this.boot) await this.boot;
  }

  release(): void {
    this.leases = Math.max(0, this.leases - 1);
  }

  /**
   * Waits for the turn of a live instance that renders one frame and releases
   * (a still), and resolves with the function that ends it.
   *
   * Stills mount in bursts - a member list's avatars - and each resolves its
   * mode before any has taken a slot, so unqueued they claim the whole cap at
   * once and starve whatever else mounts beside them. One at a time they hold
   * a single slot.
   *
   * A still settles over several frames and holds its turn until it releases.
   * That costs no throughput: the stills share one frame budget, and a turn
   * handed over inside a frame starts on what that frame has left (see
   * `LiveBackend.settle`), so running them side by side would only split the
   * same budget between them.
   */
  stillTurn(): Promise<() => void> {
    let end!: () => void;
    const turn = new Promise<void>((resolve) => (end = resolve));
    const ready = this.stillQueue.then(() => end);
    this.stillQueue = this.stillQueue.then(() => turn);
    return ready;
  }

  /**
   * Builds the device and its pipelines without holding a slot.
   *
   * The first `acquire` blocks the main thread while the wasm module loads and
   * WebGPU hands over a device, measured at 375 ms on a discrete laptop GPU.
   * Paid on a pointer-enter, it freezes the very transition it was starting.
   * A host that expects live artwork warms the engine at idle instead.
   *
   * Resolves `false` when there is no usable GPU. That is not an error: the
   * baked and static paths cover it, and they are what would have been chosen.
   * A browser without `navigator.gpu` downloads and compiles nothing. One
   * that has it is asked for an adapter while the module is fetched, so the
   * rare machine with WebGPU and no adapter fetches a module it will not use.
   *
   * Safe to call before hydration, as early as a script can run: see
   * `prewarmEngine` in `water-ui/prewarm`. The boot's stages overlap (the
   * adapter with the module, the device with whichever of them is slower),
   * so the earlier it starts the less of it is left when artwork mounts.
   *
   * Does nothing unless the presentation is `animated`: `off` draws nothing,
   * and `still` draws assets, booting the engine only for a generated scene
   * that has none, and only when one mounts.
   */
  async warm(): Promise<boolean> {
    if (getPresentation() !== 'animated') return false;
    try {
      await this.acquire();
      return true;
    } catch {
      return false;
    } finally {
      this.release();
    }
  }

  /**
   * {@link warm} in the browser's next idle period, or after `timeoutMs` if
   * the page never goes idle, so the boot does not compete with first paint.
   *
   * `delayMs` holds off the idle wait itself. The first idle period after
   * hydration tends to be when the viewer starts to interact, and the boot
   * stalls frame presentation for most of a second; a host picks how long to
   * keep it clear of that window.
   */
  warmWhenIdle(timeoutMs = WARM_IDLE_TIMEOUT_MS, { delayMs = 0 }: { delayMs?: number } = {}): Promise<boolean> {
    const delay = delayMs > 0 ? new Promise<void>((resolve) => setTimeout(resolve, delayMs)) : Promise.resolve();
    return delay
      .then(
        () =>
          new Promise<void>((resolve) => {
            if (typeof requestIdleCallback === 'function') requestIdleCallback(() => resolve(), { timeout: timeoutMs });
            else setTimeout(resolve, 0);
          }),
      )
      .then(() => this.warm());
  }

  /** Runs `listener` each time a boot ends with a usable engine, once `booting` is null. */
  onReady(listener: () => void): () => void {
    this.readyListeners.add(listener);
    return () => this.readyListeners.delete(listener);
  }

  onLost(listener: (message: string) => void): () => void {
    this.lostListeners.add(listener);
    return () => this.lostListeners.delete(listener);
  }

  stats(): EngineStats | undefined {
    if (!this.engine) return undefined;
    try {
      return this.engine.stats();
    } catch {
      return undefined;
    }
  }

  /**
   * Module, adapter and device are asked for together where they can be: the
   * module as soon as `navigator.gpu` is seen, the device as soon as the
   * probe's adapter is in hand, and the engine is created over both.
   */
  private async create(): Promise<EngineLease> {
    let loading: Promise<WasmModule> | undefined;
    if (!this.module && this.webgpuPresent()) {
      loading = this.loadModule();
      // Awaited below; a rejection must not surface as unhandled if the probe fails first.
      loading.catch(() => {});
    }
    if (!this.module) {
      const capabilities = await this.capabilities();
      if (!capabilities.webgpu || !capabilities.adapter) {
        throw new WatercolourError('WebGpuUnavailable', capabilities.reason ?? 'no WebGPU adapter');
      }
    }
    const adapter = this.probedAdapter();
    const device = requestDeviceEarly(adapter);
    if (!this.module) {
      this.module = await (loading ?? this.loadModule());
      performance.mark?.(this.marks.moduleLoaded);
    }
    const module = this.module;
    const engine = await answeringAdapterRequest(adapter, () => module.WatercolourEngine.create(), device);
    engine.maxLiveInstances = this.maxLive;
    engine.onDeviceLost((message: string) => this.handleLost(message));
    this.engine = engine;
    performance.mark?.(this.marks.engineReady);
    return { module: this.module, engine };
  }

  private handleLost(message: string): void {
    this.lostFlag = true;
    this.engine = undefined;
    this.lease = undefined;
    const error = new WatercolourError('DeviceLost', message);
    for (const listener of Array.from(this.lostListeners)) listener(error.message);
  }
}

function browserHasWebgpu(): boolean {
  return typeof navigator !== 'undefined' && !!(navigator as unknown as { gpu?: unknown }).gpu;
}

interface AdapterLike {
  requestDevice?: (descriptor?: object) => Promise<unknown>;
  features?: { has(name: string): boolean };
}

/**
 * Asks `adapter` for the engine's device now, so the request runs while the
 * module is still loading; `undefined` when there is no adapter to ask.
 *
 * The engine asks for `timestamp-query` where the adapter has it and for
 * wgpu's default limits, which are WebGPU's defaults, so no limits are named
 * here. It reads the limits and features back from the device it is given.
 */
export function requestDeviceEarly(adapter: unknown): Promise<unknown> | undefined {
  const source = adapter as AdapterLike | undefined;
  if (!source || typeof source.requestDevice !== 'function') return undefined;
  const ask = () => {
    const requiredFeatures = source.features?.has('timestamp-query') ? ['timestamp-query'] : [];
    return source.requestDevice!({ label: 'water-ui', requiredFeatures });
  };
  try {
    // An adapter hands out one device: the early script's, if it asked.
    const device = hasEarlyDevice() ? takeEarlyDevice(adapter).then((early) => early ?? ask()) : ask();
    // The engine awaits it; a rejection is reported there.
    device.catch(() => {});
    return device;
  } catch {
    return undefined;
  }
}

/**
 * Runs `create` with `navigator.gpu.requestAdapter` answering its first call
 * with `adapter`: the engine asks WebGPU for an adapter of its own, and a
 * second request is another round trip to the GPU process for the one the
 * probe already holds. Only that first call is answered.
 *
 * With `device` (see {@link requestDeviceEarly}), that adapter's first
 * `requestDevice` is answered the same way, with the device already asked
 * for.
 */
export async function answeringAdapterRequest<T>(adapter: unknown, create: () => Promise<T>, device?: Promise<unknown>): Promise<T> {
  const gpu = typeof navigator === 'undefined' ? undefined : (navigator as unknown as { gpu?: Record<string, unknown> }).gpu;
  if (!adapter || !gpu) return create();
  const own = Object.prototype.hasOwnProperty.call(gpu, 'requestAdapter');
  const previous = gpu.requestAdapter;
  const restore = () => {
    if (own) gpu.requestAdapter = previous;
    else delete gpu.requestAdapter;
  };
  gpu.requestAdapter = () => {
    restore();
    return Promise.resolve(adapter);
  };
  const target = adapter as Record<string, unknown>;
  const ownDevice = Object.prototype.hasOwnProperty.call(target, 'requestDevice');
  const previousDevice = target.requestDevice;
  const restoreDevice = () => {
    if (!device) return;
    if (ownDevice) target.requestDevice = previousDevice;
    else delete target.requestDevice;
  };
  if (device) {
    target.requestDevice = () => {
      restoreDevice();
      return device;
    };
  }
  try {
    return await create();
  } finally {
    restore();
    restoreDevice();
  }
}

let shared: EngineHost | undefined;

export function getEngineHost(): EngineHost {
  shared ??= new EngineHost();
  return shared;
}

/** Replaces the page singleton; call before the first artwork mounts. */
export function configureEngineHost(options: EngineHostOptions): EngineHost {
  shared = new EngineHost(options);
  return shared;
}
