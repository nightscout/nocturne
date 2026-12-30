export interface TokenApp {
  /** The label that the token gets, which is the name of the app. */
  readonly label: string;
  readonly scopes: readonly string[];
  /** Whether the documentation or the source of the app says what it reads, or a person tried it. */
  readonly confirmed: boolean;
}

/**
 * The smallest access that each app needs from an API token. The box "Create API token", the setup
 * guide of the docs and the pictures in it all read it here, so they cannot name different access.
 * An app that nobody could confirm gets glucose only.
 */
// @wc-ignore
export const TOKEN_APPS = {
  sugarmate: { label: "Sugarmate", scopes: ["glucose.read"], confirmed: false },
  sugarpixel: { label: "SugarPixel", scopes: ["glucose.read"], confirmed: true },
  nightwatch: { label: "Nightwatch", scopes: ["glucose.read"], confirmed: false },
  // The entries, treatments, devicestatus and profiles of v1. It never writes to the site.
  loopfollow: {
    label: "LoopFollow",
    scopes: ["glucose.read", "treatments.read", "devices.read", "therapy.read"],
    confirmed: true,
  },
} as const satisfies Readonly<Record<string, TokenApp>>;

export type TokenAppId = keyof typeof TOKEN_APPS;

/** What a follower app that is not in the list starts with. */
export const VIEWER_SCOPES = ["glucose.read"] as const;

/** The query parameter of `/settings/connectors` that opens the box for one of the apps. */
export const TOKEN_APP_PARAMETER = "create-token";

export function isTokenAppId(id: string): id is TokenAppId {
  return Object.hasOwn(TOKEN_APPS, id);
}
