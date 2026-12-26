import type { Attachment } from "svelte/attachments";

interface ImageOutcome {
  loaded?: () => void;
  failed?: () => void;
}

/**
 * Tells how an `<img>` settled, also when the server rendered it and it settled before hydration.
 * It replaces `onload` and `onerror`, which the policy refuses (content-security-policy.ts).
 */
export function imageSettled({ loaded, failed }: ImageOutcome): Attachment<HTMLImageElement> {
  return (img) => {
    const onLoad = () => loaded?.();
    const onError = () => failed?.();
    img.addEventListener("load", onLoad);
    img.addEventListener("error", onError);

    // The events of an image that has settled are gone, and `naturalWidth` cannot replace them: an
    // SVG without a size of its own has none in some browsers. The same source fires them again.
    const { src } = img;
    if (img.complete && src) img.src = src;

    return () => {
      img.removeEventListener("load", onLoad);
      img.removeEventListener("error", onError);
    };
  };
}
