import type { Socket as ClientSocket } from 'socket.io-client';

export const SOCKET_EVENT_TIMEOUT_MS = 5000;

/** The first of `events` the client receives; rejects, naming them, when none arrives within SOCKET_EVENT_TIMEOUT_MS. */
export function socketEvent(client: ClientSocket, ...events: string[]): Promise<{ event: string; args: unknown[] }> {
  return new Promise((resolve, reject) => {
    const listeners = new Map<string, (...args: unknown[]) => void>();
    const stopListening = () => {
      clearTimeout(timer);
      for (const [event, listener] of listeners) client.off(event, listener);
    };
    const timer = setTimeout(() => {
      stopListening();
      reject(new Error(`no ${events.join(' or ')} event within ${SOCKET_EVENT_TIMEOUT_MS} ms`));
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

/** Resolves when the client connects; rejects with the handshake error, or when neither arrives in time. */
export async function socketConnected(client: ClientSocket): Promise<void> {
  const { event, args } = await socketEvent(client, 'connect', 'connect_error');
  if (event === 'connect_error') throw args[0];
}

/** The reason the client was disconnected. */
export async function socketDisconnected(client: ClientSocket): Promise<string> {
  const { args } = await socketEvent(client, 'disconnect');
  return String(args[0]);
}
