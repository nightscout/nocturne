/** A phone app that a QR code or a link pairs with this instance. */
export interface QuickConnectApp {
  /** The last segment of the app's connect page address, `/connect/<id>`. */
  id: string;
  name: string;
  /** The app's own address that starts the pairing, without the instance URL it takes. */
  deepLink: string;
  downloadUrl: string;
  /** The `sourceType` of the app's records, for an app whose first data the setup waits for. */
  sourceType?: string;
  /** Whether the phone's camera reads the QR code, so its address is also useful as a link. */
  scansWithCamera: boolean;
}

export const XDRIP: QuickConnectApp = {
  id: "xdrip",
  name: "xDrip+",
  deepLink: "xdrip://connect/nocturne",
  downloadUrl: "https://github.com/NightscoutFoundation/xDrip/releases",
  sourceType: "xdrip",
  scansWithCamera: true,
};

// @wc-ignore
export const PRELUDE: QuickConnectApp = {
  id: "prelude",
  name: "Prelude",
  deepLink: "prelude://connect",
  downloadUrl: "https://github.com/nightscout/prelude/releases",
  scansWithCamera: false,
};

/** What the reader does in each app. The steps differ, so each app has its own sentences. */
export function quickConnectText(app: QuickConnectApp) {
  if (app.id === PRELUDE.id)
    return {
      intro: "Scan the QR with Prelude, then approve the code it shows you here.",
      scan: "In Prelude, select Settings → Account → Connect with QR and scan this code",
      code: "Prelude displays a short code after it scans. Enter it here to approve.",
      enterUrl:
        "In Prelude, open Settings > Account > Connect with QR (or use Manual setup), and enter this URL:",
      authorize: "Then approve the code Prelude shows you back on this site.",
    };
  return {
    intro: "Automatically configure xDrip+ with your Nocturne instance.",
    scan: "Scan this QR code with your phone's camera",
    code: "If xDrip+ shows an authorization code, enter it here.",
    enterUrl: "In xDrip+, go to Settings > Cloud Upload > Nocturne, enter this URL:",
    authorize: 'Then select "Connect to Nocturne" to authorize.',
  };
}

const withoutTrailingSlash = (url: string) => url.replace(/\/+$/, "");

/** The link that opens the app and starts its pairing with the instance at `instanceUrl`. */
export function appDeepLink(app: QuickConnectApp, instanceUrl: string): string {
  return `${app.deepLink}?url=${encodeURIComponent(withoutTrailingSlash(instanceUrl))}`;
}

/**
 * The public page a QR code holds. A phone camera opens it in the browser, where it redirects to
 * {@link appDeepLink}; Prelude's own scanner reads the instance address from it.
 */
export function connectPageUrl(app: QuickConnectApp, instanceUrl: string): string {
  return `${withoutTrailingSlash(instanceUrl)}/connect/${app.id}`;
}
