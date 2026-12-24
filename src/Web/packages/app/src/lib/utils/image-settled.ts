import { untrack } from "svelte";
import type { Attachment } from "svelte/attachments";

interface ImageOutcome {
  loaded?: () => void;
  failed?: () => void;
}

/**
 * Tells how an `<img>` settled, also when the server rendered it and it settled before hydration.
 *
 * Use it in place of `onload` and `onerror`: for those, for a spread and for `use:` on an element
 * that loads something, Svelte writes an inline event handler into the server's HTML, which the
 * content security policy refuses and no nonce can allow (inline-handler-guard.test.ts).
 */
export function imageSettled({ loaded, failed }: ImageOutcome): Attachment<HTMLImageElement> {
  return (img) => {
    const onLoad = () => loaded?.();
    const onError = () => failed?.();
    img.addEventListener("load", onLoad);
    img.addEventListener("error", onError);

    let probe: HTMLImageElement | undefined;
    if (img.complete && img.naturalWidth > 0) {
      untrack(onLoad);
    } else if (failed && img.complete && img.currentSrc) {
      // Broken, or an SVG without a size of its own, which has no natural width in some browsers.
      const src = img.currentSrc;
      probe = new Image();
      probe.onerror = () => {
        if (img.currentSrc === src) failed();
      };
      probe.src = src;
    }

    return () => {
      img.removeEventListener("load", onLoad);
      img.removeEventListener("error", onError);
      if (probe) probe.onerror = null;
    };
  };
}
