import type { ParamMatcher } from "@sveltejs/kit";
import { isWrappedImageFile } from "#lib/wrapped-host.js";

export const match = ((param): param is "card.png" | "preview.png" => isWrappedImageFile(param)) satisfies ParamMatcher;
