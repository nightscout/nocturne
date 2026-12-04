import type { ParamMatcher } from "@sveltejs/kit";
import { isWrappedToken } from "#lib/wrapped-host.js";

export const match: ParamMatcher = (param) => isWrappedToken(param);
