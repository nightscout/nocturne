import { defineParams } from "@sveltejs/kit/params";
import { isWrappedImageFile, isWrappedToken } from "#lib/wrapped-host.js";

export const params = defineParams({
  wrappedToken: (param: string) => (isWrappedToken(param) ? param : undefined),
  wrappedImage: (param: string) => (isWrappedImageFile(param) ? param : undefined),
});
