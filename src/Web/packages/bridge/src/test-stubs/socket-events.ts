import {
  io,
  type ManagerOptions,
  type Socket as ClientSocket,
  type SocketOptions,
} from "socket.io-client";

export const SOCKET_EVENT_TIMEOUT_MS = 4000;

/**
 * A client on its own connection. Without `forceNew`, socket.io-client joins the cached Manager of
 * an earlier client to the same origin and reopens with that client's request headers, and a test
 * server that listens on port 0 can be given a port an earlier test used.
 */
export function connectClient(
  url: string,
  options: Partial<ManagerOptions & SocketOptions> = {}
): ClientSocket {
  return io(url, { ...options, forceNew: true });
}

/**
 * The first of `events` the client receives; rejects, naming them, when none arrives within
 * SOCKET_EVENT_TIMEOUT_MS.
 */
export function socketEvent(
  client: ClientSocket,
  ...events: string[]
): Promise<{ event: string; args: unknown[] }> {
  return new Promise((resolve, reject) => {
    const listeners = new Map<string, (...args: unknown[]) => void>();
    const stopListening = () => {
      clearTimeout(timer);
      for (const [event, listener] of listeners) client.off(event, listener);
    };
    const timer = setTimeout(() => {
      stopListening();
      reject(new Error(`no ${events.join(" or ")} event within ${SOCKET_EVENT_TIMEOUT_MS} ms`));
    }, SOCKET_EVENT_TIMEOUT_MS);
    for (const event of events) {
      const listener = (...args: unknown[]) => {
        stopListening();
        resolve({ event, args });
      };
      listeners.set(event, listener);
      client.on(event, listener);
    }
  });
}

/**
 * Resolves when the client connects; rejects with the handshake error, or when neither arrives in
 * time.
 */
export async function socketConnected(client: ClientSocket): Promise<void> {
  const { event, args } = await socketEvent(client, "connect", "connect_error");
  if (event === "connect_error") throw args[0];
}

/** The reason the client was disconnected. */
export async function socketDisconnected(client: ClientSocket): Promise<string> {
  const { args } = await socketEvent(client, "disconnect");
  return String(args[0]);
}
