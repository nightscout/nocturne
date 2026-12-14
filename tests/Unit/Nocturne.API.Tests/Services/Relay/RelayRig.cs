using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Relay;
using Nocturne.Tests.Shared.Logging;

namespace Nocturne.API.Tests.Services.Relay;

/// <summary>This instance's relay services over an in-memory registration, against a <see cref="FakeRelay"/>.</summary>
internal sealed class RelayRig : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    public RelayRig()
    {
        Time = new FakeTimeProvider(Start);
        Relay = new FakeRelay(Time);
        Store = new InMemoryRelayRegistrationStore();
        Options = Microsoft.Extensions.Options.Options.Create(new RelayOptions { BaseUrl = FakeRelay.BaseUrl });
        Client = new RelayClient(Relay, Options, Time);
        Entitlements = new RelayEntitlements(Store, Client, Options, Time, NullLogger<RelayEntitlements>.Instance);
        Wakeup = new RelayWakeup();
        Connector = new RelayConnector(
            Store, Client, Entitlements, Wakeup, Options,
            Microsoft.Extensions.Options.Options.Create(new BaseDomainOptions { BaseDomain = "night.example" }),
            Time, NullLogger<RelayConnector>.Instance);
        State = new RelayConnectionState(Time);
        Worker = new RelayWorker(
            Store, Connector, Entitlements, Client, Relay.SocketConnector, State, Wakeup, Time, WorkerLog)
        {
            Jitter = () => 0.5,
        };
        Status = new RelayStatusReader(Store, Entitlements, State, Options, Time);
    }

    public ListLogger<RelayWorker> WorkerLog { get; } = new();
    public FakeTimeProvider Time { get; }
    public FakeRelay Relay { get; }
    public InMemoryRelayRegistrationStore Store { get; }
    public IOptions<RelayOptions> Options { get; }
    public RelayClient Client { get; }
    public RelayEntitlements Entitlements { get; }
    public RelayWakeup Wakeup { get; }
    public RelayConnector Connector { get; }
    public RelayConnectionState State { get; }
    public RelayWorker Worker { get; }
    public RelayStatusReader Status { get; }

    /// <summary>Connects through the device-code flow, approved at the first poll. Returns the instance id.</summary>
    public async Task<string> ConnectAsync(FakeRelay.TokenShape? plan = null)
    {
        (await Connector.StartAsync(CancellationToken.None)).Should().Be(RelayStartRefusal.None);
        Relay.TokenAnswers.Enqueue(FakeRelay.Approve);
        if (plan is not null)
            Relay.DefaultPlan = plan;
        await Connector.PollAsync(Store.Current.Pending!, CancellationToken.None);
        Store.Current.IsConnected.Should().BeTrue();
        return Store.Current.InstanceId!;
    }

    public ValueTask DisposeAsync() => Relay.DisposeAsync();
}
