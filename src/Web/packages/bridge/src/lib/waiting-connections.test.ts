import { createServer, type Server } from "http";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { readRealtimeGrant, signHandshakeTicket } from "./handshake-ticket.js";
import SocketIOServer from "./socketio-server.js";
import { MAX_WAITING_PER_ADDRESS, WaitingConnections } from "./waiting-connections.js";

const SECRET = "test-instance-key-0123456789";
const HOST = "rhys.nocturne.run";

describe("the count of waiting connections", () => {
  const fill = (waiting: WaitingConnections, address: string) => {
    const connections = Array.from({ length: MAX_WAITING_PER_ADDRESS }, () => ({}));
    for (const connection of connections) waiting.add(connection, address);
    return connections;
  };

  it("has room up to the limit, for each address apart", () => {
    const waiting = new WaitingConnections();
    const connections = fill(waiting, "203.0.113.4");

    expect(waiting.hasRoom("203.0.113.4")).toBe(false);
    expect(waiting.hasRoom("203.0.113.5")).toBe(true);

    waiting.release(connections[0]!);
    waiting.release(connections[0]!);
    expect(waiting.hasRoom("203.0.113.4")).toBe(true);
    waiting.add({}, "203.0.113.4");
    expect(waiting.hasRoom("203.0.113.4")).toBe(false);
  });

  it.each([
    ["2001:db8:1:2::1", "2001:0DB8:1:2:ffff:1:2:3", false],
    ["2001:db8::1", "2001:db8:0:0:5::", false],
    ["2001:db8:1:2::1", "2001:db8:1:3::1", true],
    ["::ffff:203.0.113.4", "203.0.113.4", false],
    ["::ffff:203.0.113.4", "::ffff:203.0.113.5", true],
  ])("counts %s and %s as different addresses: %s", (one, other, apart) => {
    const waiting = new WaitingConnections();
    fill(waiting, one);
    expect(waiting.hasRoom(other)).toBe(apart);
  });
});

describe("the bridge", () => {
  let http: Server;
  let bridge: SocketIOServer;
  let url: string;

  beforeEach(async () => {
    http = createServer();
    bridge = new SocketIOServer(http, {}, "nocturne.run", null, SECRET, "http://api.invalid");
    bridge.isCurrentTenant = async () => true;
    bridge.holdsTenantNow = () => true;
    await bridge.start();
    await new Promise<void>((resolve) => http.listen(0, "127.0.0.1", resolve));
    const address = http.address();
    if (typeof address === "string" || address === null) throw new Error("expected a TCP address");
    url = `http://127.0.0.1:${address.port}/socket.io/?EIO=4&transport=polling`;
  });

  afterEach(async () => {
    await bridge.stop();
    http.close();
  });

  const headers = (address: string) => ({
    "X-Forwarded-Host": HOST,
    "X-Forwarded-For": `6.6.6.6, ${address}`,
  });
  const open = (address: string) => fetch(url, { headers: headers(address) });
  const sessionOf = async (answer: Response) =>
    (JSON.parse((await answer.text()).slice(1)) as { sid: string }).sid;

  it("opens no more for an address with 200 waiting, until one signs in or closes", async () => {
    const opened = await Promise.all(
      Array.from({ length: MAX_WAITING_PER_ADDRESS }, () => open("203.0.113.4"))
    );
    expect(opened.every((answer) => answer.ok)).toBe(true);
    expect((await open("203.0.113.4")).status).toBe(403);
    expect((await open("203.0.113.5")).ok).toBe(true);

    const [first, second] = await Promise.all(opened.slice(0, 2).map(sessionOf));
    const ticket = signHandshakeTicket(
      SECRET,
      HOST,
      "0a5f2c1e-1111-4222-8333-444455556666",
      readRealtimeGrant({ tenantRelay: true })
    );
    await fetch(`${url}&sid=${first}`, {
      method: "POST",
      headers: headers("203.0.113.4"),
      body: `40${JSON.stringify({ token: ticket })}`,
    });
    await vi.waitFor(async () => expect((await open("203.0.113.4")).ok).toBe(true));
    expect((await open("203.0.113.4")).status).toBe(403);

    await fetch(`${url}&sid=${second}`, {
      method: "POST",
      headers: headers("203.0.113.4"),
      body: "1",
    });
    await vi.waitFor(async () => expect((await open("203.0.113.4")).ok).toBe(true));
  });
});
