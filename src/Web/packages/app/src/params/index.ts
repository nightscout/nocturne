/**
 * SvelteKit loads this file in plain Node during the build, where `#lib` and `.ts` imports do not
 * resolve, so the predicates the matchers use live here, import nothing of the app's, and
 * `#lib/wrapped-host.js` re-exports them.
 */
import { defineParams } from "@sveltejs/kit/params";

/** 16 lowercase Crockford base32 characters, the API's `ShareTokenGenerator` alphabet. */
const TOKEN = /^[0-9a-hjkmnp-tv-z]{16}$/;

/** The images of a link by file name, with the format the API serves each as. */
export const WRAPPED_IMAGES = { "card.png": "card", "preview.png": "preview" } as const;
export type WrappedImageFile = keyof typeof WRAPPED_IMAGES;

export function isWrappedToken(value: string): boolean {
  return TOKEN.test(value);
}

export function isWrappedImageFile(value: string): value is WrappedImageFile {
  return Object.hasOwn(WRAPPED_IMAGES, value);
}

export const params = defineParams({
  wrappedToken: (param: string) => (isWrappedToken(param) ? param : undefined),
  wrappedImage: (param: string) => (isWrappedImageFile(param) ? param : undefined),
});
