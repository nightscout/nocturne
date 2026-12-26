import net from "node:net";

/**
 * How the fake server treats a client: `silent` accepts the socket and never speaks, `mute` accepts
 * the login and then never answers a query, `answering` answers every simple query with an empty
 * result.
 */
export type FakePostgresMode = "silent" | "mute" | "answering";

export interface FakePostgres {
  url: string;
  /** The queries received, in order. */
  queries: string[];
  /** Connections still open, from the server's side. */
  open: () => number;
  /** Connections accepted so far. */
  accepted: () => number;
  /** Changes how the server treats queries from now on. */
  setMode: (mode: FakePostgresMode) => void;
  /** Closes every open connection from the server's side. */
  drop: () => void;
  stop: () => Promise<void>;
}

const frame = (type: string, body: Buffer) => {
  const header = Buffer.alloc(5);
  header.write(type, 0, "latin1");
  header.writeInt32BE(body.length + 4, 1);
  return Buffer.concat([header, body]);
};

const AUTH_OK = frame("R", Buffer.alloc(4));
const READY = frame("Z", Buffer.from("I"));
const COMPLETE = frame("C", Buffer.from("SELECT 0\0"));

export async function startFakePostgres(initial: FakePostgresMode): Promise<FakePostgres> {
  let mode = initial;
  const queries: string[] = [];
  const sockets = new Set<net.Socket>();
  let accepted = 0;

  const server = net.createServer((socket) => {
    accepted++;
    sockets.add(socket);
    socket.on("close", () => sockets.delete(socket));
    socket.on("error", () => {});

    let buffer = Buffer.alloc(0);
    let started = false;
    socket.on("data", (chunk) => {
      buffer = Buffer.concat([buffer, chunk]);
      for (;;) {
        if (!started) {
          if (buffer.length < 4 || buffer.length < buffer.readInt32BE(0)) return;
          buffer = buffer.subarray(buffer.readInt32BE(0));
          started = true;
          if (mode !== "silent") socket.write(Buffer.concat([AUTH_OK, READY]));
          continue;
        }
        if (buffer.length < 5 || buffer.length < 1 + buffer.readInt32BE(1)) return;
        const length = buffer.readInt32BE(1);
        const type = String.fromCharCode(buffer[0]);
        const body = buffer.subarray(5, 1 + length);
        buffer = buffer.subarray(1 + length);
        if (type === "X") {
          socket.end();
        } else if (type === "Q") {
          queries.push(body.toString("utf8").replace(/\0$/, ""));
          if (mode === "answering") socket.write(Buffer.concat([COMPLETE, READY]));
        }
      }
    });
  });
  await new Promise<void>((resolve) => server.listen(0, "127.0.0.1", resolve));
  const address = server.address();
  if (address === null || typeof address === "string")
    throw new Error("The fake server has no port");

  return {
    url: `postgres://nobody@127.0.0.1:${address.port}/state`,
    queries,
    open: () => sockets.size,
    accepted: () => accepted,
    setMode: (next) => {
      mode = next;
    },
    drop: () => {
      for (const socket of sockets) socket.destroy();
    },
    stop: () =>
      new Promise<void>((resolve) => {
        for (const socket of sockets) socket.destroy();
        server.close(() => resolve());
      }),
  };
}
