import { describe, it, expect, vi, afterEach } from "vitest";
import { createServer } from "http";
import type { AddressInfo } from "node:net";
import type { Socket as ClientSocket } from "socket.io-client";
import SocketIOServer, {
  ADMISSION_RECHECK_INTERVAL_MS,
  TICKET_RETRY_MS,
  UNANSWERED_COLLECTION_RETRY_MS,
} from "./socketio-server.js";
import {
  HANDSHAKE_TICKET_LIFETIME_MS,
  signHandshakeTicket,
  signOverviewTicket,
  type RealtimeGrant,
} from "./handshake-ticket.js";
import { connectClient, socketDisconnected, socketEvent } from "../test-stubs/socket-events.js";

const SECRET = "test-instance-key-0123456789";
const TENANT_ID = "0198a3c4-7e21-7b10-9d2f-5c6e7f809a1b";

/** The server, with `TENANT_ID` as the tenant every slug names. */
function servingTenant(server: SocketIOServer): SocketIOServer {
  server.isCurrentTenant = async (_slug, id) => id === TENANT_ID;
  server.holdsTenantNow = (_slug, id) => id === TENANT_ID;
  return server;
}
const HOST = "rhys.nocturne.run";

function grant(extra: Partial<RealtimeGrant> = {}): RealtimeGrant {
  return {
    tenantRelay: true,
    categories: [],
    trackers: false,
    connectors: false,
    notificationKinds: [],
    historyClamped: false,
    mayAck: false,
    ...extra,
  };
}

function admission(body: unknown) {
  return { ok: true, status: 200, json: () => Promise.resolve(body) };
}

const refused = { ok: false, status: 401 };
const failing = { ok: false, status: 503 };

function makeServer() {
  return servingTenant(
    new SocketIOServer(createServer(), {}, "nocturne.run", null, SECRET, "http://api.internal")
  );
}

/** A socket already past the handshake, with the members a re-check touches. */
function admittedSocket() {
  return {
    id: "sock1",
    connected: true,
    data: { pendingTenantSlug: "rhys" } as Record<string, unknown>,
    emit: vi.fn(),
    join: vi.fn(),
    leave: vi.fn(),
    disconnect: vi.fn(),
  };
}

describe("SocketIOServer re-admission of a socket admitted on its own credential", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    vi.useRealTimers();
  });

  it("re-checks the credential on an interval and disconnects once the API refuses it", async () => {
    vi.useFakeTimers();
    const fetchMock = vi.fn().mockResolvedValue(admission({ tenantRelay: true }));
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleAuthorize(socket as never, { secret: "sha1hash" });

    fetchMock.mockResolvedValue(refused);
    await vi.advanceTimersByTimeAsync(ADMISSION_RECHECK_INTERVAL_MS);

    const probes = fetchMock.mock.calls.filter(([url]) =>
      String(url).includes("/realtime-admission")
    );
    expect(probes).toHaveLength(2);
    expect(probes[1][1].headers["api-secret"]).toBe("sha1hash");
    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  it("leaves the rooms a narrowed admission no longer grants", async () => {
    const subject = "0a5f2c1e-1111-4222-8333-444455556666";
    const fetchMock = vi.fn().mockResolvedValue(
      admission({
        tenantRelay: true,
        subjectId: subject,
        categories: ["entries", "care"],
        historyClamped: false,
      })
    );
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleAuthorize(socket as never, { token: "phone-token" });

    fetchMock.mockResolvedValue(
      admission({
        tenantRelay: true,
        subjectId: subject,
        categories: ["entries"],
        historyClamped: false,
      })
    );
    await server.readmit(socket as never);

    expect(socket.leave.mock.calls.map(([room]) => room)).toEqual([
      "tenant:rhys:category:care",
      "tenant:rhys:legacy:treatments",
    ]);
    expect(socket.disconnect).not.toHaveBeenCalled();
  });

  it("acks a later authorize with the permissions of the latest re-check", async () => {
    const fetchMock = vi
      .fn()
      .mockResolvedValue(
        admission({ tenantRelay: true, read: true, write: true, writeTreatment: true })
      );
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleAuthorize(socket as never, { secret: "sha1hash" });

    fetchMock.mockResolvedValue(admission({ tenantRelay: true, read: true }));
    await server.readmit(socket as never);
    const callback = vi.fn();
    await server.handleAuthorize(socket as never, { secret: "sha1hash" }, callback);

    expect(callback).toHaveBeenCalledWith({ read: true, write: false, write_treatment: false });
  });

  it("narrows a restricted socket to the category rooms a fresh admission still grants", async () => {
    const fetchMock = vi
      .fn()
      .mockResolvedValue(
        admission({ tenantRelay: false, categories: ["entries", "care"], historyClamped: false })
      );
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleAuthorize(socket as never, { token: "guest-token" });
    expect(socket.join.mock.calls.map(([room]) => room).sort()).toEqual([
      "tenant:rhys:category:care",
      "tenant:rhys:category:entries",
      "tenant:rhys:legacy:entries",
      "tenant:rhys:legacy:treatments",
    ]);

    fetchMock.mockResolvedValue(
      admission({ tenantRelay: false, categories: ["entries"], historyClamped: false })
    );
    await server.readmit(socket as never);

    expect(socket.leave.mock.calls.map(([room]) => room)).toEqual([
      "tenant:rhys:category:care",
      "tenant:rhys:legacy:treatments",
    ]);
    expect(socket.disconnect).not.toHaveBeenCalled();
  });

  it("leaves every category room of a restricted socket whose admission is withdrawn", async () => {
    const fetchMock = vi
      .fn()
      .mockResolvedValue(
        admission({ tenantRelay: false, categories: ["entries", "care"], historyClamped: false })
      );
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleAuthorize(socket as never, { token: "guest-token" });

    fetchMock.mockResolvedValue(
      admission({ tenantRelay: false, categories: [], historyClamped: false })
    );
    await server.readmit(socket as never);

    expect(socket.leave.mock.calls.map(([room]) => room).sort()).toEqual([
      "tenant:rhys:category:care",
      "tenant:rhys:category:entries",
      "tenant:rhys:legacy:entries",
      "tenant:rhys:legacy:treatments",
    ]);
  });

  it("disconnects a restricted socket once the API refuses its credential", async () => {
    const fetchMock = vi
      .fn()
      .mockResolvedValue(
        admission({ tenantRelay: false, categories: ["entries"], historyClamped: false })
      );
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleAuthorize(socket as never, { token: "guest-token" });

    fetchMock.mockResolvedValue(refused);
    await server.readmit(socket as never);

    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  it("leaves every room when the admission turns restricted", async () => {
    const fetchMock = vi
      .fn()
      .mockResolvedValue(
        admission({ tenantRelay: true, categories: ["entries"], historyClamped: false })
      );
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleAuthorize(socket as never, { token: "phone-token" });

    fetchMock.mockResolvedValue(admission({ tenantRelay: false }));
    await server.readmit(socket as never);

    expect(socket.leave.mock.calls.map(([room]) => room).sort()).toEqual(
      [
        "tenant:rhys",
        "tenant:rhys:legacy",
        "tenant:rhys:category:entries",
        "tenant:rhys:legacy:entries",
      ].sort()
    );
  });

  it("keeps the socket as it is while the API gives no answer", async () => {
    const fetchMock = vi.fn().mockResolvedValue(admission({ tenantRelay: true }));
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleAuthorize(socket as never, { secret: "sha1hash" });

    fetchMock.mockResolvedValue(failing);
    await server.readmit(socket as never);
    fetchMock.mockRejectedValue(new Error("ECONNREFUSED"));
    await server.readmit(socket as never);

    expect(socket.disconnect).not.toHaveBeenCalled();
    expect(socket.leave).not.toHaveBeenCalled();
  });

  it.each([408, 429, 500])(
    "keeps the socket as it is when the API answers %i, which says nothing of its credential",
    async (status) => {
      const fetchMock = vi.fn().mockResolvedValue(admission({ tenantRelay: true }));
      vi.stubGlobal("fetch", fetchMock);
      const server = makeServer();
      const socket = admittedSocket();
      await server.handleAuthorize(socket as never, { secret: "sha1hash" });

      fetchMock.mockResolvedValue({ ok: false, status });
      await server.readmit(socket as never);

      expect(socket.disconnect).not.toHaveBeenCalled();
      expect(socket.leave).not.toHaveBeenCalled();
    }
  );

  it("joins the rooms a wider admission grants, and then tells a classic client that its deltas arrive", async () => {
    const holding = (categories: string[]) =>
      admission({ tenantRelay: false, categories, historyClamped: false });
    const fetchMock = vi.fn().mockResolvedValue(holding([]));
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    server.setRelayState("rhys", true);
    const socket = admittedSocket();
    await server.handleAuthorize(socket as never, { token: "phone-token" });
    expect(socket.join).not.toHaveBeenCalled();
    expect(socket.emit).not.toHaveBeenCalled();

    fetchMock.mockResolvedValue(holding(["entries"]));
    await server.readmit(socket as never);

    expect(socket.join.mock.calls.map(([room]) => room)).toEqual([
      "tenant:rhys:category:entries",
      "tenant:rhys:legacy:entries",
    ]);
    expect(socket.emit.mock.calls).toEqual([["connected"]]);
  });

  it("closes the transport of a classic client told that its deltas arrive, once it is granted none", async () => {
    const holding = (categories: string[]) =>
      admission({ tenantRelay: true, categories, historyClamped: false });
    const fetchMock = vi.fn().mockResolvedValue(holding(["entries"]));
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    server.setRelayState("rhys", true);
    const socket = { ...admittedSocket(), rooms: new Set(["sock1"]), conn: { close: vi.fn() } };
    await server.handleAuthorize(socket as never, { token: "phone-token" });

    await server.readmit(socket as never);
    expect(socket.conn.close).not.toHaveBeenCalled();

    fetchMock.mockResolvedValue(holding([]));
    await server.readmit(socket as never);
    expect(socket.conn.close).toHaveBeenCalledOnce();
  });

  it("drops a /storage collection the token can no longer read, and disconnects once none is left", async () => {
    const fetchMock = vi.fn().mockResolvedValue({ ok: true, status: 200, headers: new Headers() });
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleStorageSubscribe(socket as never, {
      accessToken: "aaps",
      collections: ["entries", "treatments"],
    });

    fetchMock.mockImplementation((url: URL) =>
      Promise.resolve(
        String(url).includes("/treatments")
          ? refused
          : { ok: true, status: 200, headers: new Headers() }
      )
    );
    await server.readmit(socket as never);

    expect(socket.leave.mock.calls.map(([room]) => room)).toEqual(["storage:rhys:treatments"]);
    expect(socket.disconnect).not.toHaveBeenCalled();

    fetchMock.mockResolvedValue(refused);
    await server.readmit(socket as never);

    expect(socket.leave.mock.calls.map(([room]) => room)).toEqual([
      "storage:rhys:treatments",
      "storage:rhys:entries",
    ]);
    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  const lastDayOnly = {
    ok: true,
    status: 200,
    headers: new Headers({ "X-Nocturne-History-Clamped": "true" }),
  };

  it("admits no /storage socket on a token that reads the last day only", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(lastDayOnly));
    const socket = admittedSocket();
    const ack = vi.fn();

    await makeServer().handleStorageSubscribe(
      socket as never,
      { accessToken: "aaps", collections: ["entries"] },
      ack
    );

    expect(ack).toHaveBeenCalledWith({
      success: false,
      message: "Unauthorized to receive any collection",
    });
    expect(socket.join).not.toHaveBeenCalled();
  });

  it("drops the /storage collections of a token that was limited to the last day", async () => {
    const fetchMock = vi.fn().mockResolvedValue({ ok: true, status: 200, headers: new Headers() });
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleStorageSubscribe(socket as never, {
      accessToken: "aaps",
      collections: ["entries"],
    });

    fetchMock.mockResolvedValue(lastDayOnly);
    await server.readmit(socket as never);

    expect(socket.leave.mock.calls.map(([room]) => room)).toEqual(["storage:rhys:entries"]);
    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  it("joins a /storage collection whose probe went unanswered once the API answers", async () => {
    vi.useFakeTimers();
    const fetchMock = vi
      .fn()
      .mockImplementation((url: URL) =>
        String(url).includes("/treatments")
          ? Promise.reject(
              new DOMException("The operation was aborted due to timeout", "TimeoutError")
            )
          : Promise.resolve({ ok: true, status: 200, headers: new Headers() })
      );
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    const ack = vi.fn();
    await server.handleStorageSubscribe(
      socket as never,
      { accessToken: "aaps", collections: ["entries", "treatments"] },
      ack
    );

    expect(ack).toHaveBeenCalledWith({ success: true, collections: ["entries"] });
    expect(socket.join.mock.calls.map(([room]) => room)).toEqual(["storage:rhys:entries"]);

    fetchMock.mockResolvedValue({ ok: true, status: 200, headers: new Headers() });
    await vi.advanceTimersByTimeAsync(UNANSWERED_COLLECTION_RETRY_MS);

    expect(socket.join.mock.calls.map(([room]) => room)).toEqual([
      "storage:rhys:entries",
      "storage:rhys:treatments",
    ]);
    expect(socket.leave).not.toHaveBeenCalled();
    expect(socket.disconnect).not.toHaveBeenCalled();
  });

  it("keeps a /storage socket the API could not answer for at all, and joins it once the API answers", async () => {
    const fetchMock = vi.fn().mockResolvedValue(failing);
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    const ack = vi.fn();
    await server.handleStorageSubscribe(
      socket as never,
      { accessToken: "aaps", collections: ["entries", "treatments"] },
      ack
    );

    expect(ack).toHaveBeenCalledWith({ success: true, collections: [] });
    expect(socket.join).not.toHaveBeenCalled();
    expect(socket.disconnect).not.toHaveBeenCalled();

    fetchMock.mockRejectedValue(new Error("ECONNREFUSED"));
    await server.readmit(socket as never);
    expect(socket.join).not.toHaveBeenCalled();
    expect(socket.disconnect).not.toHaveBeenCalled();

    fetchMock.mockResolvedValue({ ok: true, status: 200, headers: new Headers() });
    await server.readmit(socket as never);
    expect(socket.join.mock.calls.map(([room]) => room)).toEqual([
      "storage:rhys:entries",
      "storage:rhys:treatments",
    ]);
  });

  it("keeps a /storage socket in its rooms while the API gives no answer, and re-checks it after", async () => {
    const fetchMock = vi.fn().mockResolvedValue({ ok: true, status: 200, headers: new Headers() });
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleStorageSubscribe(socket as never, {
      accessToken: "aaps",
      collections: ["entries"],
    });

    fetchMock.mockResolvedValue(failing);
    await server.readmit(socket as never);
    expect(socket.leave).not.toHaveBeenCalled();
    expect(socket.disconnect).not.toHaveBeenCalled();

    fetchMock.mockResolvedValue(refused);
    await server.readmit(socket as never);
    expect(socket.leave.mock.calls).toEqual([["storage:rhys:entries"]]);
    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  it("goes on re-checking a /storage collection that the API granted only after an outage", async () => {
    const fetchMock = vi.fn().mockResolvedValue(failing);
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleStorageSubscribe(socket as never, {
      accessToken: "aaps",
      collections: ["entries"],
    });

    fetchMock.mockResolvedValue({ ok: true, status: 200, headers: new Headers() });
    await server.readmit(socket as never);
    expect(socket.disconnect).not.toHaveBeenCalled();

    fetchMock.mockResolvedValue(refused);
    await server.readmit(socket as never);
    expect(socket.leave.mock.calls).toEqual([["storage:rhys:entries"]]);
  });

  it("disconnects a /storage socket once the API refuses every collection it could not answer for", async () => {
    const fetchMock = vi.fn().mockResolvedValue(failing);
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleStorageSubscribe(socket as never, {
      accessToken: "aaps",
      collections: ["entries"],
    });

    fetchMock.mockResolvedValue(refused);
    await server.readmit(socket as never);

    expect(socket.join).not.toHaveBeenCalled();
    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  /** Answers a probe by the token it carries. */
  const byToken =
    (answers: Record<string, unknown>) => (_url: URL, init: { headers: Record<string, string> }) =>
      Promise.resolve(answers[init.headers.Authorization.slice("Bearer ".length)]);

  it("re-checks each /storage collection on the token that last subscribed to it", async () => {
    const ok = { ok: true, status: 200, headers: new Headers() };
    const fetchMock = vi.fn().mockResolvedValue(ok);
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleStorageSubscribe(socket as never, {
      accessToken: "old",
      collections: ["entries", "treatments"],
    });
    await server.handleStorageSubscribe(socket as never, {
      accessToken: "new",
      collections: ["entries"],
    });

    fetchMock.mockImplementation(byToken({ old: refused, new: ok }));
    await server.readmit(socket as never);

    expect(socket.leave.mock.calls).toEqual([["storage:rhys:treatments"]]);
    expect(socket.disconnect).not.toHaveBeenCalled();
  });

  it("holds a /storage collection on its proven token until the API grants the new one", async () => {
    const ok = { ok: true, status: 200, headers: new Headers() };
    const fetchMock = vi.fn().mockResolvedValue(ok);
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleStorageSubscribe(socket as never, {
      accessToken: "old",
      collections: ["entries"],
    });
    fetchMock.mockResolvedValue(failing);
    await server.handleStorageSubscribe(socket as never, {
      accessToken: "new",
      collections: ["entries"],
    });
    expect(socket.leave).not.toHaveBeenCalled();

    fetchMock.mockImplementation(byToken({ old: refused, new: failing }));
    await server.readmit(socket as never);
    expect(socket.leave.mock.calls).toEqual([["storage:rhys:entries"]]);
    expect(socket.disconnect).not.toHaveBeenCalled();

    fetchMock.mockImplementation(byToken({ new: ok }));
    socket.join.mockClear();
    await server.readmit(socket as never);
    expect(socket.join.mock.calls).toEqual([["storage:rhys:entries"]]);

    fetchMock.mockResolvedValue(refused);
    await server.readmit(socket as never);
    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  it.each([
    ["/storage", "handleStorageSubscribe", { ok: true, status: 200, headers: new Headers() }],
    [
      "/alarm",
      "handleAlarmSubscribe",
      admission({ tenantRelay: true, categories: ["treatments"], historyClamped: false }),
    ],
  ] as const)(
    "keeps a %s socket whose old token is refused while it subscribes with a new one",
    async (_nsp, subscribe, ok) => {
      const fetchMock = vi.fn().mockResolvedValue(ok);
      vi.stubGlobal("fetch", fetchMock);
      const server = makeServer();
      const socket = admittedSocket();
      await server[subscribe](socket as never, { accessToken: "old", collections: ["entries"] });

      let refuseOld: (answer: unknown) => void = () => {};
      fetchMock.mockImplementationOnce(
        () =>
          new Promise((resolve) => {
            refuseOld = resolve;
          })
      );
      const recheck = server.readmit(socket as never);
      await server[subscribe](socket as never, { accessToken: "new", collections: ["entries"] });
      refuseOld(refused);
      await recheck;

      expect(socket.leave).not.toHaveBeenCalled();
      expect(socket.disconnect).not.toHaveBeenCalled();
    }
  );

  it("does not put off the re-check of a /storage collection when the socket subscribes to another", async () => {
    vi.useFakeTimers();
    const ok = { ok: true, status: 200, headers: new Headers() };
    const fetchMock = vi.fn().mockResolvedValue(ok);
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleStorageSubscribe(socket as never, {
      accessToken: "tok",
      collections: ["entries", "food"],
    });
    fetchMock.mockImplementation((url: URL) =>
      Promise.resolve(String(url).includes("/entries") ? refused : ok)
    );

    await vi.advanceTimersByTimeAsync(ADMISSION_RECHECK_INTERVAL_MS - 10_000);
    await server.handleStorageSubscribe(socket as never, {
      accessToken: "tok",
      collections: ["food"],
    });
    await vi.advanceTimersByTimeAsync(10_000);

    expect(socket.leave.mock.calls).toEqual([["storage:rhys:entries"]]);
  });

  it("asks again soon for a joined /storage collection whose new token went unanswered", async () => {
    vi.useFakeTimers();
    const fetchMock = vi.fn().mockResolvedValue({ ok: true, status: 200, headers: new Headers() });
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleStorageSubscribe(socket as never, {
      accessToken: "old",
      collections: ["entries"],
    });
    fetchMock.mockResolvedValue(failing);
    await server.handleStorageSubscribe(socket as never, {
      accessToken: "new",
      collections: ["entries"],
    });

    fetchMock.mockResolvedValue(refused);
    await vi.advanceTimersByTimeAsync(UNANSWERED_COLLECTION_RETRY_MS);

    expect(socket.leave.mock.calls).toEqual([["storage:rhys:entries"]]);
  });

  it.each([
    ["/storage", "handleStorageSubscribe", { ok: true, status: 200, headers: new Headers() }],
    ["/alarm", "handleAlarmSubscribe", admission({ tenantRelay: true })],
  ] as const)(
    "holds a %s socket on the last token it sent, whichever is answered last, and through a re-check meanwhile",
    async (_nsp, subscribe, ok) => {
      let answerOld: (answer: unknown) => void = () => {};
      let answerNew: (answer: unknown) => void = () => {};
      const fetchMock = vi.fn().mockResolvedValue(ok);
      vi.stubGlobal("fetch", fetchMock);
      const server = makeServer();
      const socket = admittedSocket();
      await server[subscribe](socket as never, { accessToken: "first", collections: ["entries"] });

      fetchMock.mockImplementation((_url: URL, init: { headers: Record<string, string> }) => {
        const sender = init.headers.Authorization.slice("Bearer ".length);
        if (sender === "first") return Promise.resolve(refused);
        return new Promise((resolve) => {
          if (sender === "old") answerOld = resolve;
          else answerNew = resolve;
        });
      });
      const old = server[subscribe](socket as never, {
        accessToken: "old",
        collections: ["entries"],
      });
      const latest = server[subscribe](socket as never, {
        accessToken: "new",
        collections: ["entries"],
      });
      await server.readmit(socket as never);
      expect(socket.disconnect).not.toHaveBeenCalled();
      answerNew(ok);
      answerOld(ok);
      await old;
      await vi.waitFor(() =>
        expect(fetchMock.mock.lastCall?.[1].headers.Authorization).toBe("Bearer new")
      );
      answerNew(ok);
      await latest;

      fetchMock.mockImplementation(byToken({ first: refused, old: refused, new: ok }));
      await server.readmit(socket as never);
      expect(socket.disconnect).not.toHaveBeenCalled();
    }
  );

  it.each([
    ["/storage", "handleStorageSubscribe", { ok: true, status: 200, headers: new Headers() }],
    ["/alarm", "handleAlarmSubscribe", admission({ tenantRelay: true })],
  ] as const)(
    "refuses a %s token that no header can carry, on a first subscribe and a later one",
    async (_nsp, subscribe, ok) => {
      const fetchMock = vi
        .fn()
        .mockImplementation((_url: URL, init: { headers: Record<string, string> }) => {
          new Headers(init.headers);
          return Promise.resolve(ok);
        });
      vi.stubGlobal("fetch", fetchMock);
      const server = makeServer();

      for (const earlier of [[], ["good"]]) {
        for (const unsendable of ["\u20ac", "a\nb"]) {
          const socket = admittedSocket();
          const ack = vi.fn();
          for (const accessToken of earlier)
            await server[subscribe](socket as never, { accessToken, collections: ["entries"] });
          await server[subscribe](
            socket as never,
            { accessToken: unsendable, collections: ["entries"] },
            ack
          );
          expect(ack).toHaveBeenCalledWith({
            success: false,
            message: "Missing or bad accessToken",
          });
          expect(socket.disconnect).toHaveBeenCalledWith(true);
        }
      }
    }
  );

  it("still waits for a new /alarm credential after a re-check that only the old one passed", async () => {
    const ok = admission({ tenantRelay: true, categories: ["treatments"], historyClamped: false });
    const fetchMock = vi.fn().mockResolvedValue(ok);
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleAlarmSubscribe(socket as never, { accessToken: "old" });
    fetchMock.mockImplementation(byToken({ old: ok, new: failing }));
    await server.handleAlarmSubscribe(socket as never, { accessToken: "new" });
    await server.readmit(socket as never);

    fetchMock.mockImplementation(byToken({ old: refused, new: ok }));
    await server.readmit(socket as never);

    expect(socket.leave).not.toHaveBeenCalled();
    expect(socket.disconnect).not.toHaveBeenCalled();
  });

  it("re-checks an /alarm socket on an interval, and disconnects it once the API refuses its credential", async () => {
    vi.useFakeTimers();
    const fetchMock = vi.fn().mockResolvedValue(admission({ tenantRelay: true }));
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleAlarmSubscribe(socket as never, { accessToken: "aaps" });

    fetchMock.mockResolvedValue(refused);
    await vi.advanceTimersByTimeAsync(ADMISSION_RECHECK_INTERVAL_MS);

    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  it("replays no alarm to a socket that takes a new /alarm credential while it still hears alarms", async () => {
    const ok = admission({ tenantRelay: true });
    const fetchMock = vi.fn().mockResolvedValue(ok);
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleAlarmSubscribe(socket as never, { accessToken: "old" });
    fetchMock.mockResolvedValue(failing);
    await server.handleAlarmSubscribe(socket as never, { accessToken: "new" });
    server.currentAlarm = vi.fn().mockResolvedValue({ event: "alarm", alarm: { level: 1 } });

    fetchMock.mockResolvedValue(ok);
    await server.readmit(socket as never);
    fetchMock.mockImplementation(byToken({ old: refused, new: ok }));
    await server.readmit(socket as never);

    expect(socket.disconnect).not.toHaveBeenCalled();
    expect(socket.emit).not.toHaveBeenCalled();
  });

  it("keeps asking soon for a /storage collection while the API gives no answer for it", async () => {
    vi.useFakeTimers();
    const fetchMock = vi.fn().mockResolvedValue(failing);
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleStorageSubscribe(socket as never, {
      accessToken: "aaps",
      collections: ["entries"],
    });
    await vi.advanceTimersByTimeAsync(UNANSWERED_COLLECTION_RETRY_MS);

    fetchMock.mockResolvedValue({ ok: true, status: 200, headers: new Headers() });
    await vi.advanceTimersByTimeAsync(UNANSWERED_COLLECTION_RETRY_MS);

    expect(socket.join.mock.calls).toEqual([["storage:rhys:entries"]]);
  });

  it("replays no alarm to a socket that lost the alarm room meanwhile", async () => {
    let answer: (alarm: { event: "alarm"; alarm: unknown }) => void = () => {};
    const fetchMock = vi.fn().mockResolvedValue(admission({ tenantRelay: true }));
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    server.currentAlarm = () =>
      new Promise((resolve) => {
        answer = resolve;
      });
    const socket = admittedSocket();
    const subscribing = server.handleAlarmSubscribe(socket as never, { accessToken: "tok" });
    await vi.waitFor(() => expect(socket.join).toHaveBeenCalled());
    fetchMock.mockResolvedValue(refused);
    await server.readmit(socket as never);
    answer({ event: "alarm", alarm: { level: 1 } });
    await subscribing;

    expect(socket.emit).not.toHaveBeenCalled();
  });

  it("lets no slow replay of the sounding alarm hold up a later subscribe", async () => {
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(admission({ tenantRelay: true })));
    const server = makeServer();
    server.currentAlarm = () => new Promise(() => {});
    const socket = admittedSocket();
    void server.handleAlarmSubscribe(socket as never, { accessToken: "one" });

    const ack = vi.fn();
    await server.handleAlarmSubscribe(socket as never, { accessToken: "two" }, ack);

    expect(ack).toHaveBeenCalledWith({ success: true, message: "Subscribed for alarms" });
  });

  it("drops a subscribe that waited behind a refused one", async () => {
    const fetchMock = vi.fn().mockResolvedValue(refused);
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    socket.disconnect.mockImplementation(() => {
      socket.connected = false;
    });

    await Promise.all(
      [1, 2].map(() => server.handleAlarmSubscribe(socket as never, { accessToken: "wrong" }))
    );

    expect(fetchMock).toHaveBeenCalledTimes(1);
  });

  it("keeps an /alarm socket that subscribes again while the API gives no answer, on the credential it is proven on", async () => {
    vi.useFakeTimers();
    const fetchMock = vi.fn().mockResolvedValue(admission({ tenantRelay: true, mayAck: true }));
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    const ack = vi.fn();
    await server.handleAlarmSubscribe(socket as never, { accessToken: "old" });
    fetchMock.mockResolvedValue(failing);
    await server.handleAlarmSubscribe(socket as never, { accessToken: "new" }, ack);

    expect(ack).toHaveBeenCalledWith({ success: true, message: "Subscribed for alarms" });
    expect(socket.disconnect).not.toHaveBeenCalled();

    server.currentAlarm = vi.fn().mockResolvedValue({ event: "alarm", alarm: { level: 1 } });
    fetchMock.mockImplementation(byToken({ old: refused, new: failing }));
    await vi.advanceTimersByTimeAsync(UNANSWERED_COLLECTION_RETRY_MS);
    expect(socket.leave.mock.calls.slice(-2)).toEqual([["alarm:rhys"], ["alarm:rhys:treatments"]]);
    expect(socket.data.mayAck).toBe(false);
    expect(socket.disconnect).not.toHaveBeenCalled();

    socket.join.mockClear();
    fetchMock.mockImplementation(byToken({ new: admission({ tenantRelay: true, mayAck: true }) }));
    await vi.advanceTimersByTimeAsync(UNANSWERED_COLLECTION_RETRY_MS);
    expect(socket.join).toHaveBeenCalledWith("alarm:rhys");
    expect(socket.data.mayAck).toBe(true);
    expect(socket.emit).toHaveBeenCalledExactlyOnceWith("alarm", { level: 1 });
  });

  it("re-checks an /alarm socket on the credential that admitted it, not the first it presented", async () => {
    const fetchMock = vi
      .fn()
      .mockImplementation((_url: URL, init: { headers: Record<string, string> }) =>
        Promise.resolve(
          init.headers["api-secret"]
            ? admission({ tenantRelay: false })
            : admission({ tenantRelay: true })
        )
      );
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleAlarmSubscribe(socket as never, { secret: "limited", jwtToken: "jwt" });
    fetchMock.mockClear();

    await server.readmit(socket as never);

    expect(fetchMock.mock.calls.map(([, init]) => init.headers.Authorization)).toEqual([
      "Bearer jwt",
    ]);
    expect(socket.disconnect).not.toHaveBeenCalled();
  });

  it.each([
    ["refuses the token", refused],
    ["no longer admits it to the tenant relay", admission({ tenantRelay: false })],
  ])("disconnects an /alarm socket once the API %s", async (_case, answer) => {
    const fetchMock = vi.fn().mockResolvedValue(admission({ tenantRelay: true }));
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleAlarmSubscribe(socket as never, { accessToken: "aaps" });

    fetchMock.mockResolvedValue(failing);
    await server.readmit(socket as never);
    expect(socket.disconnect).not.toHaveBeenCalled();

    fetchMock.mockResolvedValue(answer);
    await server.readmit(socket as never);
    expect(socket.disconnect).toHaveBeenCalledWith(true);
  });

  it("takes an /alarm socket off the announcements once its credential reads no treatments", async () => {
    const holding = (categories: string[]) =>
      admission({ tenantRelay: true, historyClamped: false, categories });
    const fetchMock = vi.fn().mockResolvedValue(holding(["treatments"]));
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const socket = admittedSocket();
    await server.handleAlarmSubscribe(socket as never, { accessToken: "aaps" });
    expect(socket.join).toHaveBeenLastCalledWith("alarm:rhys:treatments");

    fetchMock.mockResolvedValue(holding([]));
    await server.readmit(socket as never);

    expect(socket.leave).toHaveBeenLastCalledWith("alarm:rhys:treatments");
    expect(socket.disconnect).not.toHaveBeenCalled();
  });

  it("follows the right to silence alarms across re-checks of an /alarm socket", async () => {
    const fetchMock = vi.fn().mockResolvedValue(admission({ tenantRelay: true, mayAck: false }));
    vi.stubGlobal("fetch", fetchMock);
    const server = makeServer();
    const onAlarmAck = vi.fn();
    server.onAlarmAck = onAlarmAck;
    const socket = admittedSocket();
    await server.handleAlarmSubscribe(socket as never, { accessToken: "aaps" });

    fetchMock.mockResolvedValue(admission({ tenantRelay: true, mayAck: true }));
    await server.readmit(socket as never);
    server.handleAlarmAck(socket as never, 2, "granted", 60000);

    fetchMock.mockResolvedValue(admission({ tenantRelay: true, mayAck: false }));
    await server.readmit(socket as never);
    server.handleAlarmAck(socket as never, 2, "revoked", 60000);

    expect(onAlarmAck).toHaveBeenCalledExactlyOnceWith("rhys", 2, "granted", 60000, {
      subjectId: undefined,
      grantId: undefined,
    });
  });
});

describe("SocketIOServer re-admission of a browser socket admitted on a ticket", () => {
  const clients: ClientSocket[] = [];

  afterEach(() => {
    for (const client of clients.splice(0)) client.disconnect();
  });

  async function listening() {
    const http = createServer();
    const server = servingTenant(new SocketIOServer(http, {}, "nocturne.run", null, SECRET));
    await server.start();
    await new Promise<void>((resolve) => http.listen(0, "127.0.0.1", resolve));
    return { server, port: (http.address() as AddressInfo).port };
  }

  type TicketReply = { token: string | null; denied: boolean };

  /** A browser admitted on `admitted` that answers each request for a fresh ticket with `answer()`. */
  async function browser(port: number, admitted: RealtimeGrant, answer: () => TicketReply) {
    const client = connectClient(`http://127.0.0.1:${port}`, {
      transports: ["websocket"],
      reconnection: false,
      extraHeaders: { "X-Forwarded-Host": HOST },
      auth: { token: signHandshakeTicket(SECRET, HOST, TENANT_ID, admitted) },
    });
    clients.push(client);
    client.on("realtime_ticket", (ack: (reply: TicketReply) => void) => ack(answer()));
    await socketEvent(client, "connect_ack");
    return client;
  }

  function serverSocket(server: SocketIOServer, client: ClientSocket) {
    const socket = server.getIO()!.of("/").sockets.get(client.id!);
    expect(socket).toBeDefined();
    return socket!;
  }

  it("moves the socket onto the rooms of the fresh ticket", async () => {
    const { server, port } = await listening();
    const client = await browser(port, grant({ categories: ["entries", "care"] }), () => ({
      token: signHandshakeTicket(SECRET, HOST, TENANT_ID, grant({ categories: ["entries"] })),
      denied: false,
    }));
    const socket = serverSocket(server, client);

    await server.readmit(socket);

    expect([...socket.rooms].filter((room) => room !== socket.id).sort()).toEqual(
      ["tenant:rhys", "tenant:rhys:category:entries"].sort()
    );
    await server.stop();
  });

  it("takes a restricted ticket socket off the category rooms its fresh ticket drops", async () => {
    const { server, port } = await listening();
    const client = await browser(
      port,
      grant({ tenantRelay: false, categories: ["entries", "care"] }),
      () => ({
        token: signHandshakeTicket(
          SECRET,
          HOST,
          TENANT_ID,
          grant({ tenantRelay: false, categories: ["entries"] })
        ),
        denied: false,
      })
    );
    const socket = serverSocket(server, client);
    const rooms = () => [...socket.rooms].filter((room) => room !== socket.id).sort();
    expect(rooms()).toEqual(["tenant:rhys:category:care", "tenant:rhys:category:entries"]);

    await server.readmit(socket);

    expect(rooms()).toEqual(["tenant:rhys:category:entries"]);
    await server.stop();
  });

  it("takes a restricted ticket socket off every room once its fresh ticket grants none", async () => {
    const { server, port } = await listening();
    const client = await browser(
      port,
      grant({ tenantRelay: false, categories: ["entries", "care"] }),
      () => ({
        token: signHandshakeTicket(
          SECRET,
          HOST,
          TENANT_ID,
          grant({ tenantRelay: false, categories: [] })
        ),
        denied: false,
      })
    );
    const socket = serverSocket(server, client);

    await server.readmit(socket);

    expect([...socket.rooms].filter((room) => room !== socket.id)).toEqual([]);
    await server.stop();
  });

  it.each([
    ["a denial", () => ({ token: null, denied: true })],
    [
      "a ticket minted for another host",
      () => ({
        token: signHandshakeTicket(SECRET, "other.nocturne.run", TENANT_ID, grant()),
        denied: false,
      }),
    ],
    [
      "a tampered ticket",
      () => ({
        token: signHandshakeTicket("another-key", HOST, TENANT_ID, grant()),
        denied: false,
      }),
    ],
    [
      "a ticket for a tenant its slug no longer names",
      () => ({
        token: signHandshakeTicket(SECRET, HOST, "0198a3c4-0000-7000-8000-000000000000", grant()),
        denied: false,
      }),
    ],
  ])("closes the transport of a socket that answers with %s", async (_case, answer) => {
    const { server, port } = await listening();
    const client = await browser(port, grant({ categories: ["entries"] }), answer);
    const socket = serverSocket(server, client);
    const disconnected = socketDisconnected(client);

    await server.readmit(socket);

    expect(await disconnected).toBe("transport close");
    expect(socket.connected).toBe(false);
    await server.stop();
  });

  it("closes the transport of a socket whose slug names another tenant by the time its fresh ticket is applied", async () => {
    const { server, port } = await listening();
    const client = await browser(port, grant({ categories: ["entries"] }), () => ({
      token: signHandshakeTicket(SECRET, HOST, TENANT_ID, grant({ categories: ["entries"] })),
      denied: false,
    }));
    const socket = serverSocket(server, client);
    const disconnected = socketDisconnected(client);
    let current = TENANT_ID;
    server.holdsTenantNow = (_slug, id) => id === current;
    server.isCurrentTenant = async (_slug, id) => {
      const held = id === current;
      current = "0198a3c4-0000-7000-8000-000000000001";
      return held;
    };

    await server.readmit(socket);

    expect(await disconnected).toBe("transport close");
    expect([...socket.rooms].filter((room) => room.startsWith("tenant:"))).toEqual([]);
    await server.stop();
  });

  it("keeps a socket whose browser could not fetch a ticket, until one more ticket lifetime has passed", async () => {
    const { server, port } = await listening();
    const client = await browser(port, grant({ categories: ["entries"] }), () => ({
      token: null,
      denied: false,
    }));
    const socket = serverSocket(server, client);
    const rooms = [...socket.rooms].sort();

    await server.readmit(socket);

    expect(socket.connected).toBe(true);
    expect([...socket.rooms].sort()).toEqual(rooms);

    const disconnected = socketDisconnected(client);
    socket.data.ticketGraceUntil = Date.now() - 1;
    await server.readmit(socket);

    expect(await disconnected).toBe("transport close");
    await server.stop();
  });
});

describe("SocketIOServer re-admission of a ticket socket over several ticket lifetimes", () => {
  afterEach(() => vi.useRealTimers());

  it.each([
    [
      "tenant",
      () => signHandshakeTicket(SECRET, HOST, TENANT_ID, grant()),
      (server: SocketIOServer, socket: unknown) =>
        server.authorizeHandshake(socket as never, () => {}),
    ],
    [
      "overview",
      () =>
        signOverviewTicket(SECRET, HOST, {
          subjectId: "0a5f2c1e-1111-4222-8333-444455556666",
          tenantIds: [TENANT_ID],
        }),
      (server: SocketIOServer, socket: unknown) =>
        server.authorizeOverviewHandshake(socket as never, () => {}),
    ],
  ])(
    "asks a socket on a %s ticket for a fresh one each time its ticket lapses, bears a failed fetch, and closes it on a denial",
    async (_kind, ticket, admit) => {
      vi.useFakeTimers();
      const server = makeServer();
      const answer = vi.fn(async (): Promise<{ token: string | null; denied: boolean }> => ({
        token: ticket(),
        denied: false,
      }));
      const socket = {
        ...admittedSocket(),
        handshake: { headers: { host: HOST }, auth: { token: ticket() }, query: {} },
        rooms: new Set(["sock1"]),
        conn: { close: vi.fn() },
        timeout: () => ({ emitWithAck: answer }),
      };
      await admit(server, socket);

      await vi.advanceTimersByTimeAsync(HANDSHAKE_TICKET_LIFETIME_MS);
      expect(answer).toHaveBeenCalledTimes(1);
      expect(socket.conn.close).not.toHaveBeenCalled();

      answer.mockResolvedValue({ token: null, denied: false });
      await vi.advanceTimersByTimeAsync(HANDSHAKE_TICKET_LIFETIME_MS);
      expect(answer).toHaveBeenCalledTimes(2);
      expect(socket.conn.close).not.toHaveBeenCalled();

      answer.mockResolvedValue({ token: null, denied: true });
      await vi.advanceTimersByTimeAsync(TICKET_RETRY_MS);
      expect(answer).toHaveBeenCalledTimes(3);
      expect(socket.conn.close).toHaveBeenCalledOnce();
    }
  );
});
