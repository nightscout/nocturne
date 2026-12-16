using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Relay;
using Nocturne.Core.Contracts.Auth;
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
        var baseDomain = Microsoft.Extensions.Options.Options.Create(BaseDomain);
        Connector = new RelayConnector(
            Store, Client, Entitlements, Wakeup, Options, baseDomain, Time, NullLogger<RelayConnector>.Instance);
        State = new RelayConnectionState(Time);
        SignIn = new RelaySignIn(
            Store, Entitlements, Providers.Object, SignInSwitch, Options, baseDomain, Time, NullLogger<RelaySignIn>.Instance);
        Worker = new RelayWorker(
            Store, Connector, Entitlements, Client, Relay.SocketConnector, State, Wakeup, SignIn, Time, WorkerLog)
        {
            Jitter = () => 0.5,
        };
        Status = new RelayStatusReader(Store, Entitlements, State, Options, baseDomain, Providers.Object, Subjects.Object, SignInSwitch, Time);
    }

    public ListLogger<RelayWorker> WorkerLog { get; } = new();

    /// <summary>The <c>oidc_providers</c> rows, which the worker keeps the relay row of in step with the offer.</summary>
    public Mock<IOidcProviderRepository> Providers { get; } = new();

    /// <summary>The subjects, which the status counts the people who sign in only through the relay among.</summary>
    public Mock<ISubjectRepository> Subjects { get; } = new();

    public RelaySignIn SignIn { get; }

    /// <summary>The platform setting "Offer sign-in through Nocturne Relay", on until a test turns it off.</summary>
    public InMemoryRelaySignInSwitch SignInSwitch { get; } = new();

    /// <summary>The server's base domain, which a test may change before it connects.</summary>
    public BaseDomainOptions BaseDomain { get; } = new() { BaseDomain = "night.example" };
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
        Relay.Decisions.Enqueue(FakeRelay.Approve);
        if (plan is not null)
            Relay.DefaultPlan = plan;
        await Connector.PollAsync(Store.Current.Pending!, CancellationToken.None);
        Store.Current.IsConnected.Should().BeTrue();
        return Store.Current.InstanceId!;
    }

    public ValueTask DisposeAsync() => Relay.DisposeAsync();
}

/// <summary>An <see cref="IRelaySignInSwitch"/> held in memory.</summary>
internal sealed class InMemoryRelaySignInSwitch : IRelaySignInSwitch
{
    public bool On { get; set; } = true;

    public Task<bool> IsOnAsync(CancellationToken ct) => Task.FromResult(On);

    public Task SetAsync(bool on, CancellationToken ct)
    {
        On = on;
        return Task.CompletedTask;
    }
}
