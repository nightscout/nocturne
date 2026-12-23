/**
 * Stand-in for `#lib/watercolour-deferral.svelte.js` whose first-interaction window passes only
 * when the test calls `releaseWatercolour`, so a test can assert what a page shows before its
 * deferred watercolour and after, and whose `artworkLoaded` settles once the artwork has been
 * imported and handed to its owner. Artwork that draws a still is due at once. Install with
 * `vi.mock("#lib/watercolour-deferral.svelte.js", () =>
 * import("#lib/test-stubs/watercolour-deferral.svelte.js"))`.
 */
import { watercolourDue, watercolourWanted } from "#lib/stores/illustrations.svelte.js";
import { lazyComponent, type AnyComponent } from "#lib/utils/lazy-component.svelte.js";

const deferral = $state({ due: false });
let imports: Promise<unknown>[] = [];
let importAsked = Promise.withResolvers<void>();

function forgetImports(): void {
  imports = [];
  importAsked = Promise.withResolvers<void>();
}

export const WATERCOLOUR_DEFER_MS = 5000;

export function deferredWatercolour({ needsEngine = true }: { needsEngine?: boolean } = {}): {
  readonly due: boolean;
} {
  return {
    get due() {
      return watercolourDue(!needsEngine || deferral.due);
    },
  };
}

/** As the real one once hydration is over: a component test mounts on the client. */
export function incidentalWatercolour(): { readonly shown: boolean } {
  return {
    get shown() {
      return watercolourWanted();
    },
  };
}

function lazyArtwork<C extends AnyComponent>(
  loader: () => Promise<{ default: C }>,
  wanted: () => boolean,
  needsEngine: boolean
): { readonly component: C | null } {
  const lazy = lazyComponent(() => {
    const imported = loader();
    imports.push(imported);
    importAsked.resolve();
    return imported;
  });
  const window = deferredWatercolour({ needsEngine });
  $effect(() => {
    if (window.due && wanted()) lazy.open = true;
  });
  return {
    get component() {
      return lazy.component;
    },
  };
}

export function deferredArtwork<C extends AnyComponent>(
  loader: () => Promise<{ default: C }>,
  wanted: () => boolean = () => true
): { readonly component: C | null } {
  return lazyArtwork(loader, wanted, true);
}

export function stillArtwork<C extends AnyComponent>(
  loader: () => Promise<{ default: C }>,
  wanted: () => boolean = () => true
): { readonly component: C | null } {
  return lazyArtwork(loader, wanted, false);
}

export function releaseWatercolour(): void {
  forgetImports();
  deferral.due = true;
}

export function resetWatercolour(): void {
  forgetImports();
  deferral.due = false;
}

/**
 * Settles once every artwork import asked for so far has been imported and handed to its owner.
 * Waits for the first request, so call it only when one is due.
 */
export async function artworkLoaded(): Promise<void> {
  await importAsked.promise;
  await Promise.all(imports);
}
