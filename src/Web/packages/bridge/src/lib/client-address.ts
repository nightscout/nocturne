import { BlockList, isIP } from "net";

/** The API's forwarded-header settings, which the web server and the bridge read too. */
export interface ForwardedSettings {
  /** How many X-Forwarded-For entries, from the right, trusted hops wrote. */
  forwardLimit?: string;
  /** The proxies whose entry counts, as comma-separated addresses and CIDR ranges. */
  knownProxies?: string;
  knownNetworks?: string;
}

/**
 * The hops whose X-Forwarded-For entry is trusted: one, unless the operator set a whole number
 * above it.
 */
function trustedHops({ forwardLimit }: ForwardedSettings): number {
  const limit = Number(forwardLimit || 1);
  return Number.isInteger(limit) && limit > 1 ? limit : 1;
}

/**
 * The addresses the operator declared as proxies, or undefined when none are declared and every hop
 * counts. An entry that is no address or range names nobody.
 */
function declaredProxies({ knownProxies, knownNetworks }: ForwardedSettings) {
  const entries = (list: string | undefined) =>
    (list ?? "")
      .split(",")
      .map((entry) => entry.trim())
      .filter(Boolean);
  const proxies = entries(knownProxies);
  const networks = entries(knownNetworks);
  if (proxies.length + networks.length === 0) return undefined;

  const declared = new BlockList();
  for (const proxy of proxies) {
    if (isIP(proxy)) declared.addAddress(proxy, family(proxy));
  }
  for (const network of networks) {
    const [address = "", prefix = ""] = network.split("/");
    if (
      isIP(address) &&
      /^\d+$/.test(prefix) &&
      Number(prefix) <= (isIP(address) === 6 ? 128 : 32)
    ) {
      declared.addSubnet(address, Number(prefix), family(address));
    }
  }
  return declared;
}

const family = (address: string) => (isIP(address) === 6 ? "ipv6" : "ipv4");

/**
 * The address a request came from: the X-Forwarded-For entry the outermost trusted hop wrote,
 * counted from the right, else the `peer` of the connection. When proxies are declared, an entry
 * counts only if the hop that wrote it is one of them, as on the API.
 *
 * The edge is configured to write exactly one entry, so on every shipped topology that is the last
 * one. The first entry is the caller's to choose.
 */
export function clientAddress(
  forwardedFor: string | null | undefined,
  peer: string | null,
  settings: ForwardedSettings
): string | null {
  const entries = forwardedFor?.split(",").reverse() ?? [];
  const declared = declaredProxies(settings);
  let client = peer;

  for (const entry of entries.slice(0, trustedHops(settings))) {
    if (declared && !(client && isIP(client) && declared.check(client, family(client)))) break;
    const address = entry.trim();
    if (!address) break;
    client = address;
  }
  return client;
}
