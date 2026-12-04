import type { Reroute } from "@sveltejs/kit";
import { wrappedLinkPath } from "#lib/wrapped-host.js";

export const reroute: Reroute = ({ url }) => wrappedLinkPath(url.pathname);
