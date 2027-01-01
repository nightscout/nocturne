import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { HubConnection, HubConnectionState } from "@microsoft/signalr";
import MessageTranslator from "./message-translator.js";

const signalr = vi.hoisted(() => ({
  buildConnection: vi.fn(),
}));

vi.mock("@microsoft/signalr", () => {
  class HubConnectionBuilder {
    withUrl() {
      return this;
    }

    configureLogging() {
      return this;
    }

    build() {
      return signalr.buildConnection();
    }
  }

  return { HubConnectionBuilder, LogLevel: { Information: 1 } };
});

import SignalRClient from "./signalr-client.js";

type Deferred<T> = {
  promise: Promise<T>;
  reject: (error: Error) => void;
  resolve: (value: T) => void;
};

function deferred<T>(): Deferred<T> {
  let resolve!: (value: T) => void;
  let reject!: (error: Error) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, reject, resolve };
}

class FakeHubConnection {
  state: HubConnectionState = "Disconnected" as HubConnectionState;
  start: ReturnType<typeof vi.fn>;
  stop = vi.fn(async () => {
    this.state = "Disconnected" as HubConnectionState;
    this.closeHandler?.();
  });
  invoke = vi.fn(async <T>(methodName: string): Promise<T> => {
    const result =
      methodName === "Authorize" ? { success: true } : { success: true, collections: [] };
    return result as T;
  });

  private closeHandler: (() => void) | undefined;

  constructor(start: () => Promise<void> = async () => {}) {
    this.start = vi.fn(async () => {
      this.state = "Connecting" as HubConnectionState;
      try {
        await start();
        this.state = "Connected" as HubConnectionState;
      } catch (error) {
        this.state = "Disconnected" as HubConnectionState;
        throw error;
      }
    });
  }

  onclose(handler: (error?: Error) => void): void {
    this.closeHandler = handler;
  }

  onreconnecting(_handler: (error?: Error) => void): void {}

  onreconnected(_handler: (connectionId?: string) => void): void {}

  on(_methodName: string, _handler: (...args: unknown[]) => void): void {}

  emitClose(): void {
    this.state = "Disconnected" as HubConnectionState;
    this.closeHandler?.();
  }
}

function queueConnections(...connections: FakeHubConnection[]): void {
  let nextConnection = 0;
  signalr.buildConnection.mockImplementation(() => {
    const connection = connections[nextConnection++];
    if (!connection) throw new Error("No fake SignalR connection was queued");
    return connection as unknown as HubConnection;
  });
}

const silentTranslator = () =>
  new MessageTranslator(
    { setRelayState: () => {}, catchUpAlarms: async () => {} } as never,
    "rhys"
  );

function createClient(withAlarmHub = false, translator = silentTranslator()): SignalRClient {
  return new SignalRClient(translator, {
    hubUrl: "http://api/hubs/data",
    ...(withAlarmHub ? { alarmHubUrl: "http://api/hubs/alarm" } : {}),
    reconnectAttempts: 3,
    reconnectDelay: 100,
    maxReconnectDelay: 1000,
    instanceKey: "test-instance-key",
  });
}

describe("SignalRClient connection lifecycle", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    signalr.buildConnection.mockReset();
  });

  afterEach(() => {
    vi.clearAllTimers();
    vi.useRealTimers();
  });

  it("reports the relay up once subscribed to storage events, and down when the data hub closes", async () => {
    const data = new FakeHubConnection();
    queueConnections(data);
    const translator = silentTranslator();
    const relayState = vi.spyOn(translator, "handleRelayState");
    const client = createClient(false, translator);

    await client.connect();
    expect(relayState.mock.calls).toEqual([[true]]);

    await data.stop();
    expect(relayState.mock.calls).toEqual([[true], [false]]);
    await client.disconnect();
  });

  it("does not report the relay up when the hub refuses the subscription", async () => {
    const data = new FakeHubConnection();
    data.invoke.mockImplementation(
      async (methodName: string) => ({ success: methodName === "Authorize" }) as never
    );
    queueConnections(data);
    const translator = silentTranslator();
    const relayState = vi.spyOn(translator, "handleRelayState");
    const client = createClient(false, translator);

    await client.connect();

    expect(relayState.mock.calls).toEqual([[false]]);
    await client.disconnect();
  });

  it("reports the relay up again once it connects after a loss", async () => {
    const hubs = Array.from({ length: 4 }, () => new FakeHubConnection());
    queueConnections(...hubs);
    const translator = silentTranslator();
    const relayState = vi.spyOn(translator, "handleRelayState");
    const client = createClient(true, translator);
    await client.connect();

    hubs[0].emitClose();
    await vi.advanceTimersByTimeAsync(5_000);

    const states = relayState.mock.calls.map(([relayed]) => relayed);
    expect(states.filter((state, i) => state !== states[i - 1])).toEqual([true, false, true]);
    await client.disconnect();
  });

  it("reports no relay for an attempt whose alarm hub fails, however often", async () => {
    const refused = () => Promise.reject(new Error("refused"));
    const data = [new FakeHubConnection(), new FakeHubConnection(), new FakeHubConnection()];
    const alarms = [
      new FakeHubConnection(refused),
      new FakeHubConnection(refused),
      new FakeHubConnection(),
    ];
    queueConnections(...data.flatMap((hub, i) => [hub, alarms[i]]));
    const translator = silentTranslator();
    const relayState = vi.spyOn(translator, "handleRelayState");
    const client = createClient(true, translator);

    await client.connect();
    await vi.advanceTimersByTimeAsync(5_000);

    expect(alarms[2].state).toBe("Connected");
    expect(relayState.mock.calls.filter(([relayed]) => relayed)).toHaveLength(1);
    expect(relayState.mock.lastCall).toEqual([true]);
    await client.disconnect();
  });

  it("reports no relay when the data hub closes while the alarm hub starts", async () => {
    const gate = deferred<void>();
    const data = new FakeHubConnection();
    queueConnections(data, new FakeHubConnection(() => gate.promise));
    const translator = silentTranslator();
    const relayState = vi.spyOn(translator, "handleRelayState");
    const client = createClient(true, translator);

    const connecting = client.connect();
    await vi.advanceTimersByTimeAsync(0);
    data.emitClose();
    gate.resolve();
    await connecting;

    expect(relayState.mock.calls).not.toContainEqual([true]);
    await client.disconnect();
  });

  it("shares one in-flight connection attempt between concurrent connect calls", async () => {
    const startGate = deferred<void>();
    const connection = new FakeHubConnection(() => startGate.promise);
    queueConnections(connection);
    const client = createClient();

    const first = client.connect();
    const second = client.connect();
    expect(signalr.buildConnection).toHaveBeenCalledTimes(1);

    startGate.resolve();
    await Promise.all([first, second]);

    expect(connection.start).toHaveBeenCalledTimes(1);
    expect(client.isConnected()).toBe(true);
  });

  it("stops already-connected hubs when a later hub fails before retrying", async () => {
    const data = new FakeHubConnection();
    const failedAlarm = new FakeHubConnection(async () => {
      throw new Error("alarm unavailable");
    });
    const retryData = new FakeHubConnection();
    const retryAlarm = new FakeHubConnection();
    queueConnections(data, failedAlarm, retryData, retryAlarm);
    const client = createClient(true);

    await client.connect();

    expect(data.stop).toHaveBeenCalledTimes(1);
    expect(client.isConnected()).toBe(false);

    await vi.advanceTimersByTimeAsync(100);

    expect(retryData.start).toHaveBeenCalledTimes(1);
    expect(retryAlarm.start).toHaveBeenCalledTimes(1);
    expect(client.isConnected()).toBe(true);
  });

  it("does not start immediately when an in-flight attempt schedules a replacement backoff", async () => {
    const startGate = deferred<void>();
    const first = new FakeHubConnection(() => startGate.promise);
    const retry = new FakeHubConnection();
    queueConnections(first, retry);
    const client = createClient();

    const pendingConnect = client.connect();
    first.emitClose();
    await vi.advanceTimersByTimeAsync(100);

    startGate.reject(new Error("network unavailable"));
    await pendingConnect;

    expect(signalr.buildConnection).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(199);
    expect(signalr.buildConnection).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(retry.start).toHaveBeenCalledTimes(1);
  });

  it("coalesces close events from multiple hubs into one retry", async () => {
    const data = new FakeHubConnection();
    const alarm = new FakeHubConnection();
    const retryData = new FakeHubConnection();
    const retryAlarm = new FakeHubConnection();
    queueConnections(data, alarm, retryData, retryAlarm);
    const client = createClient(true);
    await client.connect();

    data.emitClose();
    alarm.emitClose();

    await vi.advanceTimersByTimeAsync(100);

    expect(signalr.buildConnection).toHaveBeenCalledTimes(4);
    expect(retryData.start).toHaveBeenCalledTimes(1);
    expect(retryAlarm.start).toHaveBeenCalledTimes(1);
  });

  it("reconnects when the alarm hub alone closes, and again after each later loss", async () => {
    const hubs = Array.from({ length: 6 }, () => new FakeHubConnection());
    queueConnections(...hubs);
    const client = createClient(true);
    await client.connect();

    for (const alarm of [hubs[1], hubs[3]]) {
      alarm.emitClose();
      await vi.advanceTimersByTimeAsync(0);
      expect(client.isConnected()).toBe(false);
      await vi.advanceTimersByTimeAsync(100);
      expect(client.isConnected()).toBe(true);
    }
    expect(hubs[5].start).toHaveBeenCalledTimes(1);
  });

  it("stops remaining hubs when one hub closes before retrying", async () => {
    const data = new FakeHubConnection();
    const alarm = new FakeHubConnection();
    const retryData = new FakeHubConnection();
    const retryAlarm = new FakeHubConnection();
    queueConnections(data, alarm, retryData, retryAlarm);
    const client = createClient(true);
    await client.connect();

    data.emitClose();
    await vi.advanceTimersByTimeAsync(0);

    expect(alarm.stop).toHaveBeenCalledTimes(1);
    expect(client.isConnected()).toBe(false);

    await vi.advanceTimersByTimeAsync(100);

    expect(retryData.start).toHaveBeenCalledTimes(1);
    expect(retryAlarm.start).toHaveBeenCalledTimes(1);
    expect(client.isConnected()).toBe(true);
  });

  it("waits for a pending start before disconnecting and prevents another retry", async () => {
    const startGate = deferred<void>();
    const connection = new FakeHubConnection(() => startGate.promise);
    queueConnections(connection);
    const client = createClient();

    const pendingConnect = client.connect();
    const pendingDisconnect = client.disconnect();
    startGate.resolve();
    await Promise.all([pendingConnect, pendingDisconnect]);

    expect(connection.stop).toHaveBeenCalledTimes(1);
    await vi.advanceTimersByTimeAsync(5000);
    expect(signalr.buildConnection).toHaveBeenCalledTimes(1);
    expect(client.isConnected()).toBe(false);
  });

  it("keeps retrying past the configured attempt limit, caps backoff and resets it after recovery", async () => {
    const failures = Array.from(
      { length: 9 },
      () =>
        new FakeHubConnection(async () => {
          throw new Error("API unavailable");
        })
    );
    const recovered = new FakeHubConnection();
    const reconnected = new FakeHubConnection();
    queueConnections(...failures, recovered, reconnected);
    const client = createClient();
    await client.connect();

    for (const delay of [100, 200, 400, 800, 1000, 1000, 1000, 1000, 1000]) {
      const attempts = signalr.buildConnection.mock.calls.length;
      await vi.advanceTimersByTimeAsync(delay - 1);
      expect(signalr.buildConnection).toHaveBeenCalledTimes(attempts);
      await vi.advanceTimersByTimeAsync(1);
      expect(signalr.buildConnection).toHaveBeenCalledTimes(attempts + 1);
    }
    expect(client.isConnected()).toBe(true);
    recovered.emitClose();
    await vi.advanceTimersByTimeAsync(99);
    expect(reconnected.start).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(1);
    expect(client.isConnected()).toBe(true);

    reconnected.emitClose();
    await client.disconnect();
    await vi.advanceTimersByTimeAsync(10000);
    expect(signalr.buildConnection).toHaveBeenCalledTimes(11);
  });
});

describe("SignalRClient reconnect confirmation", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    signalr.buildConnection.mockReset();
  });

  afterEach(() => {
    vi.clearAllTimers();
    vi.useRealTimers();
  });

  function confirmedClient(confirmReconnect: () => Promise<boolean>): SignalRClient {
    return new SignalRClient(silentTranslator(), {
      hubUrl: "http://api/hubs/data",
      reconnectAttempts: 3,
      reconnectDelay: 100,
      maxReconnectDelay: 1000,
      instanceKey: "test-instance-key",
      confirmReconnect,
    });
  }

  it("backs off from a hub that closes the connection right after its handshake, as from a failed connect", async () => {
    // The API completes the handshake, then closes a connection whose host resolves to a tenant
    // other than the expected one; the invocation in flight fails with it.
    const refusing = () => {
      const hub = new FakeHubConnection();
      hub.invoke = vi.fn(async () => {
        hub.emitClose();
        throw new Error("Invocation canceled due to the underlying connection being closed.");
      });
      return hub;
    };
    queueConnections(...Array.from({ length: 4 }, refusing));
    const client = confirmedClient(async () => true);

    await client.connect();
    expect(signalr.buildConnection).toHaveBeenCalledTimes(1);

    for (const delay of [100, 200, 400]) {
      const built = signalr.buildConnection.mock.calls.length;
      await vi.advanceTimersByTimeAsync(delay - 1);
      expect(signalr.buildConnection).toHaveBeenCalledTimes(built);
      await vi.advanceTimersByTimeAsync(1);
      expect(signalr.buildConnection).toHaveBeenCalledTimes(built + 1);
    }
    await client.disconnect();
  });

  it("reconnects a lost connection only once its tenant is confirmed", async () => {
    const first = new FakeHubConnection();
    const second = new FakeHubConnection();
    queueConnections(first, second);
    const confirmation = deferred<boolean>();
    const confirmReconnect = vi.fn(() => confirmation.promise);
    const client = confirmedClient(confirmReconnect);
    await client.connect();

    first.emitClose();
    await vi.advanceTimersByTimeAsync(100);
    expect(confirmReconnect).toHaveBeenCalledTimes(1);
    expect(second.start).not.toHaveBeenCalled();

    confirmation.resolve(true);
    await vi.advanceTimersByTimeAsync(0);
    expect(client.isConnected()).toBe(true);
  });

  it("does not reconnect while its tenant goes unconfirmed, and asks again", async () => {
    const first = new FakeHubConnection();
    const second = new FakeHubConnection();
    queueConnections(first, second);
    const confirmReconnect = vi.fn().mockResolvedValueOnce(false).mockResolvedValue(true);
    const client = confirmedClient(confirmReconnect);
    await client.connect();

    first.emitClose();
    await vi.advanceTimersByTimeAsync(100);
    expect(second.start).not.toHaveBeenCalled();

    await vi.advanceTimersByTimeAsync(200);
    expect(confirmReconnect).toHaveBeenCalledTimes(2);
    expect(client.isConnected()).toBe(true);
  });

  it("stops retrying once its tenant is gone and the client is disconnected", async () => {
    const first = new FakeHubConnection();
    queueConnections(first);
    const held: { client?: SignalRClient } = {};
    const confirmReconnect = vi.fn(async () => {
      await held.client!.disconnect();
      return false;
    });
    const client = confirmedClient(confirmReconnect);
    held.client = client;
    await client.connect();

    first.emitClose();
    await vi.advanceTimersByTimeAsync(10000);

    expect(confirmReconnect).toHaveBeenCalledTimes(1);
    expect(signalr.buildConnection).toHaveBeenCalledTimes(1);
  });
});

describe("SignalRClient current alarm", () => {
  beforeEach(() => {
    signalr.buildConnection.mockReset();
  });

  async function connectedWith(currentAlarm: unknown): Promise<SignalRClient> {
    const alarmConnection = new FakeHubConnection();
    const subscribe = alarmConnection.invoke.getMockImplementation()!;
    alarmConnection.invoke.mockImplementation(async (methodName: string) =>
      methodName === "CurrentAlarm" ? currentAlarm : subscribe(methodName)
    );
    queueConnections(new FakeHubConnection(), alarmConnection);
    const client = createClient(true);
    await client.connect();
    return client;
  }

  it.each([
    [2, "urgent_alarm"],
    [1, "alarm"],
  ])("names a level %i alarm %s", async (level, event) => {
    const notify = { level, title: "Urgent low", group: "0192a3b4-0000-7000-8000-000000000001" };
    const client = await connectedWith(notify);

    expect(await client.currentAlarm()).toEqual({ event, alarm: expect.objectContaining(notify) });
  });

  it("names no alarm when nothing sounds", async () => {
    const client = await connectedWith(null);

    expect(await client.currentAlarm()).toBeNull();
  });
});

describe("SignalRClient v2 alarms", () => {
  beforeEach(() => {
    signalr.buildConnection.mockReset();
  });

  function answering(answer: unknown, subscribed = true): FakeHubConnection {
    const alarmConnection = new FakeHubConnection();
    alarmConnection.invoke.mockImplementation(
      async (methodName: string) =>
        (methodName === "OverlayAlarms" ? answer : { success: subscribed }) as never
    );
    queueConnections(new FakeHubConnection(), alarmConnection);
    return alarmConnection;
  }

  it("names each alarm that sounds as clients hear it, the id of its raise included", async () => {
    answering({
      cleared: true,
      sounding: [
        { level: 1, title: "High", raiseId: "a" },
        { level: 2, title: "Urgent low", raiseId: "b" },
      ],
    });
    const client = createClient(true);
    expect(await client.overlayAlarms()).toBeNull();
    await client.connect();

    expect(await client.overlayAlarms()).toEqual({
      cleared: true,
      sounding: [
        { event: "alarm", alarm: expect.objectContaining({ title: "High", raiseId: "a" }) },
        {
          event: "urgent_alarm",
          alarm: expect.objectContaining({ title: "Urgent low", raiseId: "b" }),
        },
      ],
    });
  });

  it.each([
    [undefined, null],
    [{}, { cleared: false, sounding: [] }],
  ])("reads the AlarmHub's answer %s as %s", async (answer, read) => {
    answering(answer);
    const client = createClient(true);
    await client.connect();

    expect(await client.overlayAlarms()).toEqual(read);
  });

  it.each([true, false])(
    "asks what was missed once the hub sends alarms: %s",
    async (subscribed) => {
      answering(null, subscribed);
      const translator = silentTranslator();
      const relayed = vi.spyOn(translator, "handleAlarmRelay");

      await createClient(true, translator).connect();

      expect(relayed).toHaveBeenCalledTimes(subscribed ? 1 : 0);
    }
  );

  it("reports the relay up only once the missed alarms are sent", async () => {
    answering(null);
    const translator = silentTranslator();
    let sent!: () => void;
    vi.spyOn(translator, "handleAlarmRelay").mockReturnValue(
      new Promise((resolve) => (sent = resolve))
    );
    const relayState = vi.spyOn(translator, "handleRelayState");

    const connecting = createClient(true, translator).connect();
    await vi.waitFor(() => expect(sent).toBeDefined());
    await new Promise((resolve) => setTimeout(resolve, 10));
    expect(relayState).not.toHaveBeenCalled();
    sent();
    await connecting;

    expect(relayState).toHaveBeenCalledWith(true);
  });
});

describe("SignalRClient alarm ack", () => {
  beforeEach(() => {
    signalr.buildConnection.mockReset();
  });

  it("acks on the AlarmHub for the subscriber, sending null for what it does not name", async () => {
    const alarmConnection = new FakeHubConnection();
    queueConnections(new FakeHubConnection(), alarmConnection);
    const client = createClient(true);
    await client.connect();

    await client.invokeAlarmAck(2, "excursion-id", 60000, {
      subjectId: "0192a3b4-0000-7000-8000-000000000001",
    });

    expect(alarmConnection.invoke).toHaveBeenCalledWith("AckFor", 2, "excursion-id", 60000, {
      subjectId: "0192a3b4-0000-7000-8000-000000000001",
      grantId: null,
    });
  });
});
