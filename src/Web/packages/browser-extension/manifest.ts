import type { Target } from "./src/lib/target";

/** The Firefox add-on id. It names the listing on addons.mozilla.org, so it never changes. */
export const GECKO_ID = "browser-extension@getnocturne.dev";

export const ICON_SIZES = [16, 32, 48, 96, 128] as const;

/** Chrome's MV3 manifest, with the keys only Firefox reads. */
export type Manifest = Omit<chrome.runtime.ManifestV3, "background"> & {
  background: { service_worker: string; type: "module" } | { scripts: string[]; type: "module" };
  browser_specific_settings?: {
    gecko: {
      id: string;
      strict_min_version: string;
      data_collection_permissions: { required: string[]; optional?: string[] };
    };
    gecko_android?: { strict_min_version: string };
  };
};

/**
 * The extension's manifest for one browser, written into the build by the `extension-manifest`
 * plugin in vite.config.ts so its version is the package's.
 */
export function manifest(target: Target, version: string): Manifest {
  const icons = Object.fromEntries(ICON_SIZES.map((size) => [size, `icons/icon-${size}.png`]));
  const common = {
    manifest_version: 3,
    name: "Nocturne",
    description:
      "Your current glucose on the toolbar, with your Nocturne alerts and notifications.",
    version,
    homepage_url: "https://getnocturne.dev/docs/browser-extension",
    icons,
    action: { default_popup: "popup.html", default_title: "Nocturne", default_icon: icons },
    options_ui: { page: "options.html", open_in_tab: true },
    permissions: ["storage", "alarms", "notifications"],
    // The server is the person's own, so its origin is asked for when they connect it.
    optional_host_permissions: ["https://*/*", "http://*/*"],
  } satisfies Omit<Manifest, "background">;

  if (target === "chrome") {
    return {
      ...common,
      // OffscreenCanvas oklch() colours and WebSocket activity that keeps the service worker alive.
      minimum_chrome_version: "120",
      background: { service_worker: "background.js", type: "module" },
    };
  }

  // Firefox has no extension service worker; its background is an event page running the same
  // module. data_collection_permissions is read from Firefox 140, and from 142 on Android.
  return {
    ...common,
    background: { scripts: ["background.js"], type: "module" },
    browser_specific_settings: {
      gecko: {
        id: GECKO_ID,
        strict_min_version: "140.0",
        // Sign-in tokens and alert acknowledgements go to the Nocturne site the person connects,
        // and nowhere else (docs/browser-extension-privacy in the portal).
        data_collection_permissions: { required: ["authenticationInfo", "healthInfo"] },
      },
      gecko_android: { strict_min_version: "142.0" },
    },
  };
}
