import { createHmac } from "crypto";
import { clientAddress } from "@nocturne/bridge/client-address";
import {
  ForwardedHeaders__ForwardLimit,
  ForwardedHeaders__KnownNetworks,
  ForwardedHeaders__KnownProxies,
  INSTANCE_KEY,
} from "$app/env/private";

/**
 * Carriage of the end user's address across the SSR hop to the API.
 *
 * Calls made for a page or remote function leave this container, not the browser. See
 * `ClientAddressResolver` on the API for why the address is signed and what it is used for.
 */

/** Must stay in sync with `ServiceNames.Headers.ClientIp` on the API. */
export const CLIENT_IP_HEADER = "X-Nocturne-Client-Ip";

/** Must stay in sync with `ServiceNames.Headers.ClientIpSignature` on the API. */
export const CLIENT_IP_SIGNATURE_HEADER = "X-Nocturne-Client-Ip-Signature";

/** The part of SvelteKit's RequestEvent the address is read from. */
export interface ClientAddressSource {
  request: Request;
  getClientAddress(): string;
}

/**
 * The peer of the connection this container accepted, or null while prerendering, where none
 * exists.
 */
function peerAddress(event: ClientAddressSource): string | null {
  try {
    return event.getClientAddress() || null;
  } catch {
    return null;
  }
}

/** The address of the browser this request came from, by the rule the realtime bridge uses too. */
export function getClientAddress(event: ClientAddressSource): string | null {
  return clientAddress(event.request.headers.get("x-forwarded-for"), peerAddress(event), {
    forwardLimit: ForwardedHeaders__ForwardLimit,
    knownProxies: ForwardedHeaders__KnownProxies,
    knownNetworks: ForwardedHeaders__KnownNetworks,
  });
}

/**
 * Headers naming the end user of an onward API call, signed with the instance key.
 *
 * Empty when there is no address or no instance key to sign with. The API then uses the connection
 * it sees, which is this container (see `ClientAddressResolver`).
 */
export function clientAddressHeaders(event: ClientAddressSource): Record<string, string> {
  const instanceKey = INSTANCE_KEY;
  const address = getClientAddress(event);
  if (!instanceKey || !address) return {};

  return {
    [CLIENT_IP_HEADER]: address,
    [CLIENT_IP_SIGNATURE_HEADER]: createHmac("sha256", instanceKey).update(address).digest("hex"),
  };
}
