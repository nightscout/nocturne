/**
 * The address in Rockit's connect QR code. Rockit's own scanner reads the instance origin from it.
 * Rockit registers no link that starts a sign-in, so a phone's camera app only opens the page.
 *
 * @param instanceUrl — the Nocturne instance origin URL (with or without trailing slash)
 */
export function buildRockitConnectPageUrl(instanceUrl: string): string {
  return `${instanceUrl.replace(/\/+$/, "")}/connect/rockit`;
}
